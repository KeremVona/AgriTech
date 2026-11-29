using System.Collections.Concurrent;
using AgriTech.Api.Configuration;
using AgriTech.Api.Messaging;
using Microsoft.Extensions.Options;

namespace AgriTech.Api.Services;

/// <summary>
/// Background simulation worker modeling realistic hourly/sub-hourly soil moisture loss,
/// sinusoidal diurnal temperature/humidity cycles, and Li-ion battery discharge across active parcels (BACK-305).
///
/// Key invariants:
///   - Internal virtual clock ticks every 5–60 simulated minutes (configured via SoilSimulator:SimulatedTickMinutes).
///   - Daylight moisture decays continuously via hourly FAO-56 ETc; nighttime moisture stabilizes (ETc = 0).
///   - Strictly bounded O(active parcels) in-memory state with zero unbounded collections over 24h+ loops.
///   - Publishes SensorTelemetryMessage directly to Eclipse Mosquitto via ISimulatorMqttPublisher (agritech_simulator).
/// </summary>
public sealed class SoilTelemetrySimulatorWorker : BackgroundService, ISoilTelemetrySimulator
{
    private readonly SoilSimulatorOptions _options;
    private readonly ISoilPhysicsEngine _physicsEngine;
    private readonly ICropPhenologyService _phenologyService;
    private readonly ISimulatorParcelSource _parcelSource;
    private readonly ISimulatorMqttPublisher _publisher;
    private readonly ILogger<SoilTelemetrySimulatorWorker> _logger;

    private readonly SemaphoreSlim _tickLock = new(1, 1);
    private readonly ConcurrentDictionary<Guid, VirtualParcelSensorState> _parcelStates = new();
    private readonly ConcurrentDictionary<Guid, decimal> _pendingIrrigationReboundMm = new();
    private readonly Dictionary<Guid, SimulatedParcelContext> _cachedContexts = new();

    private long _simulatedClockUtcTicks;
    private DateOnly _lastContextDate;
    private long _ticksSinceLastRefresh;
    private long _totalTicksExecuted;
    private long _totalPacketsPublished;
    private long _totalPublishFailures;
    private volatile bool _isRunning;
    private int _disposed;

    public SoilTelemetrySimulatorWorker(
        IOptions<SoilSimulatorOptions> options,
        ISoilPhysicsEngine physicsEngine,
        ICropPhenologyService phenologyService,
        ISimulatorParcelSource parcelSource,
        ISimulatorMqttPublisher publisher,
        ILogger<SoilTelemetrySimulatorWorker> logger)
        : this(options, physicsEngine, phenologyService, parcelSource, publisher, logger, initialSimulatedClockUtc: null)
    {
    }

    internal SoilTelemetrySimulatorWorker(
        IOptions<SoilSimulatorOptions> options,
        ISoilPhysicsEngine physicsEngine,
        ICropPhenologyService phenologyService,
        ISimulatorParcelSource parcelSource,
        ISimulatorMqttPublisher publisher,
        ILogger<SoilTelemetrySimulatorWorker> logger,
        DateTimeOffset? initialSimulatedClockUtc)
    {
        _options = options?.Value ?? throw new ArgumentNullException(nameof(options));
        _physicsEngine = physicsEngine ?? throw new ArgumentNullException(nameof(physicsEngine));
        _phenologyService = phenologyService ?? throw new ArgumentNullException(nameof(phenologyService));
        _parcelSource = parcelSource ?? throw new ArgumentNullException(nameof(parcelSource));
        _publisher = publisher ?? throw new ArgumentNullException(nameof(publisher));
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));

        var startUtc = initialSimulatedClockUtc?.ToUniversalTime() ?? TruncateToCurrentUtcHour(DateTimeOffset.UtcNow);
        _simulatedClockUtcTicks = startUtc.UtcTicks;
        _ticksSinceLastRefresh = Math.Max(1, _options.ParcelRefreshIntervalTicks);
    }

    /// <inheritdoc />
    public SimulatorStatusDto GetStatus()
    {
        var clockUtc = new DateTimeOffset(Interlocked.Read(ref _simulatedClockUtcTicks), TimeSpan.Zero);
        var snapshots = _parcelStates.Values
            .Select(s => s.ToSnapshot())
            .OrderBy(s => s.ParcelName, StringComparer.OrdinalIgnoreCase)
            .ToArray();

        return new SimulatorStatusDto(
            Enabled: _options.Enabled,
            IsRunning: _isRunning,
            MqttPublisherConnected: _publisher.IsConnected,
            SimulatedClockUtc: clockUtc,
            SimulatedTickMinutes: _options.SimulatedTickMinutes,
            RealTickIntervalMs: _options.RealTickIntervalMs,
            ActiveParcelCount: snapshots.Length,
            TotalTicksExecuted: Interlocked.Read(ref _totalTicksExecuted),
            TotalPacketsPublished: Interlocked.Read(ref _totalPacketsPublished),
            TotalPublishFailures: Interlocked.Read(ref _totalPublishFailures),
            Parcels: snapshots);
    }

    /// <inheritdoc />
    public bool QueueIrrigationRebound(Guid parcelId, decimal waterDepthMm)
    {
        if (parcelId == Guid.Empty || waterDepthMm <= 0m)
        {
            return false;
        }

        if (!_parcelStates.ContainsKey(parcelId))
        {
            return false;
        }

        _pendingIrrigationReboundMm.AddOrUpdate(parcelId, waterDepthMm, (_, existing) => existing + waterDepthMm);
        return true;
    }

    /// <inheritdoc />
    public async Task<SimulatorTickSummaryDto> ExecuteTickAsync(CancellationToken cancellationToken = default)
    {
        await _tickLock.WaitAsync(cancellationToken);
        try
        {
            int tickMinutes = Math.Clamp(
                _options.SimulatedTickMinutes,
                SoilSimulatorOptions.MinSimulatedTickMinutes,
                SoilSimulatorOptions.MaxSimulatedTickMinutes);
            double durationHours = tickMinutes / 60.0;

            var tickStartUtc = new DateTimeOffset(Interlocked.Read(ref _simulatedClockUtcTicks), TimeSpan.Zero);
            var tickEndUtc = tickStartUtc.AddMinutes(tickMinutes);
            var simulatedDate = DateOnly.FromDateTime(tickEndUtc.UtcDateTime);

            // Refresh active parcel list & weather_cache on first tick, day rollover, or periodic interval
            int refreshInterval = Math.Max(1, _options.ParcelRefreshIntervalTicks);
            bool needsRefresh =
                _cachedContexts.Count == 0 ||
                _lastContextDate != simulatedDate ||
                _ticksSinceLastRefresh >= refreshInterval;

            if (needsRefresh)
            {
                await RefreshActiveParcelsLockedAsync(simulatedDate, tickStartUtc, cancellationToken);
            }
            else
            {
                _ticksSinceLastRefresh++;
            }

            int parcelsProcessed = 0;
            int packetsPublished = 0;
            int publishFailures = 0;

            double startHourOfDay = tickStartUtc.TimeOfDay.TotalHours;
            double endHourOfDay = tickEndUtc.TimeOfDay.TotalHours;

            foreach (var context in _cachedContexts.Values)
            {
                cancellationToken.ThrowIfCancellationRequested();

                if (!_parcelStates.TryGetValue(context.ParcelId, out var state))
                {
                    state = InitializeParcelState(context, tickStartUtc);
                    _parcelStates[context.ParcelId] = state;
                }

                // Resolve dynamic FAO-56 Kc and effective root depth Z_r from BACK-302 CropPhenologyService
                (decimal kc, decimal rootDepthM) = ResolveCropAgronomics(context, simulatedDate);
                decimal dailyEtcMm = Math.Max(0m, kc * context.DailyEt0Mm);

                // Drain any queued irrigation rebound water (mm) from TODO-306 valve events
                decimal appliedIrrigationMm = _pendingIrrigationReboundMm.TryRemove(context.ParcelId, out var queuedMm)
                    ? queuedMm
                    : 0m;

                // Distribute daily effective rainfall proportionally across the day's ticks
                decimal tickRainMm = context.DailyEffectiveRainMm > 0m
                    ? context.DailyEffectiveRainMm * (decimal)(durationHours / SoilPhysicsEngine.HoursPerDay)
                    : 0m;

                var moistureStep = _physicsEngine.AdvanceSoilMoisture(new SoilMoistureStepInput(
                    CurrentMoisturePct: state.SoilMoisturePct,
                    DailyEtcMm: dailyEtcMm,
                    StartHourOfDay: startHourOfDay,
                    DurationHours: durationHours,
                    EffectiveRootDepthMeters: rootDepthM,
                    FieldCapacityPct: context.FieldCapacityPct,
                    WiltingPointPct: context.WiltingPointPct,
                    SaturationPct: context.SaturationPct,
                    HydraulicConductivityMmPerHour: context.HydraulicConductivityMmPerHour,
                    SolarDayStartHour: _options.SolarDayStartHour,
                    SolarDayEndHour: _options.SolarDayEndHour,
                    AppliedIrrigationMm: appliedIrrigationMm,
                    EffectiveRainMm: tickRainMm));

                decimal soilTempC = _physicsEngine.ComputeDiurnalTemperature(
                    endHourOfDay,
                    context.TempMinC,
                    context.TempMaxC);

                decimal ambientHumidityPct = _physicsEngine.ComputeDiurnalHumidity(
                    endHourOfDay,
                    context.MeanAmbientHumidityPct);

                decimal nextBatteryV = _physicsEngine.AdvanceBatteryVoltage(
                    state.BatteryVoltage,
                    durationHours,
                    _options.BatteryDischargeVoltsPerDay,
                    _options.BatteryTxDrawVoltsPerPacket,
                    _options.MinBatteryVoltage);

                // Mutate fixed-size parcel state in place (zero history accumulation / zero memory leak)
                state.Update(
                    parcelName: context.ParcelName,
                    nodeId: context.NodeId,
                    soilMoisturePct: moistureStep.NextMoisturePct,
                    soilTemperatureC: soilTempC,
                    ambientHumidityPct: ambientHumidityPct,
                    batteryVoltage: nextBatteryV,
                    lastTickEtcMm: moistureStep.TickEtcMm,
                    lastSimulatedAtUtc: tickEndUtc);

                var packet = new SensorTelemetryMessage
                {
                    NodeId = context.NodeId,
                    ParcelId = context.ParcelId,
                    Timestamp = tickEndUtc,
                    SoilMoisturePct = Math.Round(moistureStep.NextMoisturePct, 2, MidpointRounding.AwayFromZero),
                    SoilTemperatureC = soilTempC,
                    AmbientHumidityPct = ambientHumidityPct,
                    BatteryVoltage = Math.Round(nextBatteryV, 2, MidpointRounding.AwayFromZero)
                };

                parcelsProcessed++;
                bool published = await _publisher.PublishTelemetryAsync(packet, cancellationToken);
                if (published)
                {
                    packetsPublished++;
                    Interlocked.Increment(ref _totalPacketsPublished);
                }
                else
                {
                    publishFailures++;
                    Interlocked.Increment(ref _totalPublishFailures);
                }
            }

            // Advance internal virtual clock only after all parcels complete the tick cleanly
            Interlocked.Exchange(ref _simulatedClockUtcTicks, tickEndUtc.UtcTicks);
            Interlocked.Increment(ref _totalTicksExecuted);

            _logger.LogDebug(
                "Simulation tick complete ({Start:HH:mm} -> {End:HH:mm} UTC, {Minutes}m): Parcels={Parcels}, Published={Published}, Failed={Failed}.",
                tickStartUtc, tickEndUtc, tickMinutes, parcelsProcessed, packetsPublished, publishFailures);

            return new SimulatorTickSummaryDto(
                TickStartUtc: tickStartUtc,
                TickEndUtc: tickEndUtc,
                ParcelsProcessed: parcelsProcessed,
                PacketsPublished: packetsPublished,
                PublishFailures: publishFailures);
        }
        finally
        {
            try { _tickLock.Release(); } catch (ObjectDisposedException) { }
        }
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        if (!_options.Enabled)
        {
            _logger.LogInformation("SoilTelemetrySimulatorWorker is disabled via configuration (SoilSimulator:Enabled = false).");
            return;
        }

        _isRunning = true;
        _logger.LogInformation(
            "Starting SoilTelemetrySimulatorWorker (Tick={SimulatedMinutes} sim-min every {RealMs}ms, Broker={Host}:{Port}, User='{User}').",
            _options.SimulatedTickMinutes,
            _options.RealTickIntervalMs,
            _options.MqttHost,
            _options.MqttPort,
            _options.Username);

        try
        {
            if (_options.InitialDelaySeconds > 0)
            {
                await Task.Delay(TimeSpan.FromSeconds(_options.InitialDelaySeconds), stoppingToken);
            }

            // Execute an initial tick promptly after startup delay
            await SafeExecuteTickAsync(stoppingToken);

            var interval = TimeSpan.FromMilliseconds(Math.Max(50, _options.RealTickIntervalMs));
            using var timer = new PeriodicTimer(interval);

            while (await timer.WaitForNextTickAsync(stoppingToken))
            {
                await SafeExecuteTickAsync(stoppingToken);
            }
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
            _logger.LogInformation("SoilTelemetrySimulatorWorker stopping gracefully.");
        }
        finally
        {
            _isRunning = false;
            await _publisher.DisconnectAsync(CancellationToken.None);
        }
    }

    private async Task SafeExecuteTickAsync(CancellationToken stoppingToken)
    {
        try
        {
            await ExecuteTickAsync(stoppingToken);
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Unhandled error during soil telemetry simulation tick. Worker will continue on next interval.");
        }
    }

    private async Task RefreshActiveParcelsLockedAsync(
        DateOnly simulatedDate,
        DateTimeOffset nowUtc,
        CancellationToken cancellationToken)
    {
        var initializedIds = _parcelStates.Count > 0
            ? new HashSet<Guid>(_parcelStates.Keys)
            : null;
        var activeParcels = await _parcelSource.LoadActiveParcelsAsync(simulatedDate, initializedIds, cancellationToken);

        _cachedContexts.Clear();
        var activeIds = new HashSet<Guid>(activeParcels.Count);

        foreach (var parcel in activeParcels)
        {
            _cachedContexts[parcel.ParcelId] = parcel;
            activeIds.Add(parcel.ParcelId);

            if (!_parcelStates.ContainsKey(parcel.ParcelId))
            {
                _parcelStates[parcel.ParcelId] = InitializeParcelState(parcel, nowUtc);
            }
        }

        // Prune removed parcels from both sensor state and pending irrigation rebound queue (prevents TOCTOU leak)
        foreach (var existingId in _parcelStates.Keys)
        {
            if (!activeIds.Contains(existingId))
            {
                _parcelStates.TryRemove(existingId, out _);
            }
        }

        foreach (var queuedId in _pendingIrrigationReboundMm.Keys)
        {
            if (!activeIds.Contains(queuedId))
            {
                _pendingIrrigationReboundMm.TryRemove(queuedId, out _);
            }
        }

        _lastContextDate = simulatedDate;
        _ticksSinceLastRefresh = 1;
    }

    private VirtualParcelSensorState InitializeParcelState(SimulatedParcelContext context, DateTimeOffset nowUtc)
    {
        decimal initialMoisturePct;
        if (context.LastObservedMoisturePct.HasValue && context.LastObservedMoisturePct.Value > 0m)
        {
            initialMoisturePct = Math.Clamp(
                context.LastObservedMoisturePct.Value,
                context.WiltingPointPct * 0.5m,
                context.SaturationPct);
        }
        else
        {
            decimal fill = Math.Clamp(_options.InitialAvailableWaterFraction, 0.10m, 1.00m);
            initialMoisturePct = context.WiltingPointPct + (fill * (context.FieldCapacityPct - context.WiltingPointPct));
        }

        decimal initialTempC = _physicsEngine.ComputeDiurnalTemperature(
            nowUtc.TimeOfDay.TotalHours,
            context.TempMinC,
            context.TempMaxC);

        decimal initialHumidityPct = _physicsEngine.ComputeDiurnalHumidity(
            nowUtc.TimeOfDay.TotalHours,
            context.MeanAmbientHumidityPct);

        return new VirtualParcelSensorState(
            parcelId: context.ParcelId,
            parcelName: context.ParcelName,
            nodeId: context.NodeId,
            soilMoisturePct: Math.Round(initialMoisturePct, 6, MidpointRounding.AwayFromZero),
            soilTemperatureC: initialTempC,
            ambientHumidityPct: initialHumidityPct,
            batteryVoltage: Math.Max(_options.MinBatteryVoltage, _options.InitialBatteryVoltage),
            lastSimulatedAtUtc: nowUtc);
    }

    private (decimal Kc, decimal RootDepthM) ResolveCropAgronomics(SimulatedParcelContext context, DateOnly simulatedDate)
    {
        try
        {
            decimal kc = _phenologyService.CalculateCurrentKc(context.CropName, context.PlantingDate, simulatedDate);
            decimal zr = _phenologyService.CalculateEffectiveRootDepthMeters(
                context.CropName,
                context.PlantingDate,
                simulatedDate,
                context.CropMaxRootDepthM);

            return (kc, zr > 0m ? zr : _options.DefaultRootDepthMeters);
        }
        catch (Exception ex) when (ex is ArgumentException or KeyNotFoundException)
        {
            decimal fallbackZr = context.CropMaxRootDepthM.HasValue && context.CropMaxRootDepthM.Value > 0m
                ? context.CropMaxRootDepthM.Value
                : _options.DefaultRootDepthMeters;
            _logger.LogDebug(
                "Crop '{CropName}' not in phenology config for parcel {ParcelId}; using fallback Kc={Kc}, Zr={Zr}m.",
                context.CropName, context.ParcelId, context.FallbackKc, fallbackZr);
            return (context.FallbackKc, fallbackZr);
        }
    }

    private static DateTimeOffset TruncateToCurrentUtcHour(DateTimeOffset utcNow)
        => new(utcNow.Year, utcNow.Month, utcNow.Day, utcNow.Hour, 0, 0, TimeSpan.Zero);

    public override void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }

        _tickLock.Dispose();
        base.Dispose();
    }

    /// <summary>
    /// Fixed-size mutable per-parcel sensor register container (no unbounded history arrays).
    /// Synchronized via a lightweight lock for clean snapshot reads.
    /// </summary>
    private sealed class VirtualParcelSensorState
    {
        private readonly object _sync = new();

        public Guid ParcelId { get; }
        public string ParcelName { get; private set; }
        public string NodeId { get; private set; }
        public decimal SoilMoisturePct { get; private set; }
        public decimal SoilTemperatureC { get; private set; }
        public decimal AmbientHumidityPct { get; private set; }
        public decimal BatteryVoltage { get; private set; }
        public decimal LastTickEtcMm { get; private set; }
        public DateTimeOffset LastSimulatedAtUtc { get; private set; }

        public VirtualParcelSensorState(
            Guid parcelId,
            string parcelName,
            string nodeId,
            decimal soilMoisturePct,
            decimal soilTemperatureC,
            decimal ambientHumidityPct,
            decimal batteryVoltage,
            DateTimeOffset lastSimulatedAtUtc)
        {
            ParcelId = parcelId;
            ParcelName = parcelName;
            NodeId = nodeId;
            SoilMoisturePct = soilMoisturePct;
            SoilTemperatureC = soilTemperatureC;
            AmbientHumidityPct = ambientHumidityPct;
            BatteryVoltage = batteryVoltage;
            LastSimulatedAtUtc = lastSimulatedAtUtc;
        }

        public void Update(
            string parcelName,
            string nodeId,
            decimal soilMoisturePct,
            decimal soilTemperatureC,
            decimal ambientHumidityPct,
            decimal batteryVoltage,
            decimal lastTickEtcMm,
            DateTimeOffset lastSimulatedAtUtc)
        {
            lock (_sync)
            {
                ParcelName = parcelName;
                NodeId = nodeId;
                SoilMoisturePct = soilMoisturePct;
                SoilTemperatureC = soilTemperatureC;
                AmbientHumidityPct = ambientHumidityPct;
                BatteryVoltage = batteryVoltage;
                LastTickEtcMm = lastTickEtcMm;
                LastSimulatedAtUtc = lastSimulatedAtUtc;
            }
        }

        public SimulatedParcelSnapshotDto ToSnapshot()
        {
            lock (_sync)
            {
                return new SimulatedParcelSnapshotDto(
                    ParcelId: ParcelId,
                    ParcelName: ParcelName,
                    NodeId: NodeId,
                    SoilMoisturePct: Math.Round(SoilMoisturePct, 2, MidpointRounding.AwayFromZero),
                    SoilTemperatureC: SoilTemperatureC,
                    AmbientHumidityPct: AmbientHumidityPct,
                    BatteryVoltage: Math.Round(BatteryVoltage, 2, MidpointRounding.AwayFromZero),
                    LastTickEtcMm: Math.Round(LastTickEtcMm, 4, MidpointRounding.AwayFromZero),
                    LastSimulatedAtUtc: LastSimulatedAtUtc);
            }
        }
    }
}
