using System.Collections.Concurrent;
using AgriTech.Api.Configuration;
using AgriTech.Api.Data;
using AgriTech.Api.Messaging;
using AgriTech.Api.Models;
using AgriTech.Api.Models.DTOs;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;

namespace AgriTech.Api.Services;

/// <summary>
/// Valve actuator command handler &amp; time-series telemetry query service (BACK-306).
/// Orchestrates race-free irrigation_events transitions (PENDING -&gt; IN_PROGRESS -&gt; COMPLETED / ABORTED)
/// under per-parcel locks, enforces fail-safe MQTT VALVE_TRIGGER_OPEN / VALVE_TRIGGER_CLOSE delivery,
/// and serves irrigation-api-contract.md endpoints (§2, §3, §4, §5).
/// </summary>
public sealed class ValveActuatorService : IValveActuatorService
{
    public const string ReasonManualOverride = "MANUAL_OPERATOR_OVERRIDE";
    public const string ReasonDurationCompleted = "IRRIGATION_DURATION_COMPLETED";
    public const string ReasonOperatorAborted = "OPERATOR_ABORTED";

    private static readonly int[] AllowedManualDurations = { 15, 30, 45, 60 };
    private static readonly ConcurrentDictionary<Guid, SemaphoreSlim> ParcelValveLocks = new();

    private readonly AgriTechDbContext _dbContext;
    private readonly IMqttClientService _mqttClientService;
    private readonly ICropPhenologyService _phenologyService;
    private readonly IIrrigationSchedulingEngine _schedulingEngine;
    private readonly IValveActuationSignal _valveSignal;
    private readonly TelemetryIngestionOptions _options;
    private readonly ILogger<ValveActuatorService> _logger;

    public ValveActuatorService(
        AgriTechDbContext dbContext,
        IMqttClientService mqttClientService,
        ICropPhenologyService phenologyService,
        IIrrigationSchedulingEngine schedulingEngine,
        IValveActuationSignal valveSignal,
        IOptions<TelemetryIngestionOptions> options,
        ILogger<ValveActuatorService> logger)
    {
        _dbContext = dbContext ?? throw new ArgumentNullException(nameof(dbContext));
        _mqttClientService = mqttClientService ?? throw new ArgumentNullException(nameof(mqttClientService));
        _phenologyService = phenologyService ?? throw new ArgumentNullException(nameof(phenologyService));
        _schedulingEngine = schedulingEngine ?? throw new ArgumentNullException(nameof(schedulingEngine));
        _valveSignal = valveSignal ?? throw new ArgumentNullException(nameof(valveSignal));
        _options = options?.Value ?? throw new ArgumentNullException(nameof(options));
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
    }

    /// <inheritdoc />
    public async Task<ValveCycleSummaryDto> ProcessLifecycleCycleAsync(
        DateTime? utcNow = null,
        CancellationToken cancellationToken = default)
    {
        var nowUtc = utcNow.HasValue
            ? IrrigationSchedulingEngine.EnsureUtc(utcNow.Value)
            : DateTime.UtcNow;

        double acceleration = Math.Clamp(_options.ValveDurationAccelerationFactor, 0.01, 3600.0);
        int eventsCompleted = 0;
        int eventsOpened = 0;
        int dispatchFailures = 0;

        // ── Phase A: Complete expired IN_PROGRESS runs (IN_PROGRESS -> COMPLETED) ──
        var inProgressCandidates = await _dbContext.IrrigationEvents
            .AsNoTracking()
            .Where(e => e.Status == IrrigationEventConstants.StatusInProgress)
            .OrderBy(e => e.ActualStart)
            .Select(e => new { e.Id, e.ParcelId, e.ActualStart, e.ScheduledStart, e.DurationMinutes })
            .ToListAsync(cancellationToken);

        foreach (var candidate in inProgressCandidates)
        {
            var startedAt = IrrigationSchedulingEngine.EnsureUtc(candidate.ActualStart ?? candidate.ScheduledStart);
            double effectiveElapsedMinutes = (nowUtc - startedAt).TotalMinutes * acceleration;
            if (effectiveElapsedMinutes < candidate.DurationMinutes)
            {
                continue;
            }

            var parcelLock = ParcelValveLocks.GetOrAdd(candidate.ParcelId, _ => new SemaphoreSlim(1, 1));
            await parcelLock.WaitAsync(cancellationToken);
            try
            {
                // Re-verify live DB status under per-parcel lock (prevents overwriting concurrent ABORTED)
                var evt = await _dbContext.IrrigationEvents
                    .FirstOrDefaultAsync(
                        e => e.Id == candidate.Id && e.Status == IrrigationEventConstants.StatusInProgress,
                        cancellationToken);

                if (evt is null)
                {
                    continue;
                }

                // Fail-safe close: only mark COMPLETED once VALVE_TRIGGER_CLOSE is acknowledged by Mosquitto
                bool closePublished = await TryPublishCloseCommandAsync(evt, ReasonDurationCompleted, cancellationToken);
                if (!closePublished)
                {
                    dispatchFailures++;
                    _logger.LogWarning(
                        "Deferring COMPLETED transition for event {EventId} (parcel {ParcelId}): VALVE_TRIGGER_CLOSE could not be published; will retry.",
                        evt.Id, evt.ParcelId);
                    continue;
                }

                evt.Status = IrrigationEventConstants.StatusCompleted;
                evt.CompletedAt = nowUtc;
                await _dbContext.SaveChangesAsync(cancellationToken);
                eventsCompleted++;

                _logger.LogInformation(
                    "Completed irrigation event {EventId} for parcel {ParcelId} after {DurationMin} min (Volume={VolumeL:F1}L).",
                    evt.Id, evt.ParcelId, evt.DurationMinutes, evt.WaterVolumeLiters);
            }
            finally
            {
                parcelLock.Release();
            }
        }

        // ── Phase B: Dispatch due PENDING runs (PENDING -> IN_PROGRESS + VALVE_TRIGGER_OPEN) ──
        var duePendingCandidates = await _dbContext.IrrigationEvents
            .AsNoTracking()
            .Where(e => e.Status == IrrigationEventConstants.StatusPending && e.ScheduledStart <= nowUtc)
            .OrderBy(e => e.ScheduledStart)
            .ThenBy(e => e.MadeAt)
            .Select(e => new { e.Id, e.ParcelId, e.TriggerType, e.ScheduledStart })
            .ToListAsync(cancellationToken);

        var orderedPending = duePendingCandidates
            .OrderByDescending(e => string.Equals(e.TriggerType, IrrigationEventConstants.TriggerManualOverride, StringComparison.Ordinal))
            .ThenBy(e => e.ScheduledStart)
            .ToList();

        foreach (var candidate in orderedPending)
        {
            var parcelLock = ParcelValveLocks.GetOrAdd(candidate.ParcelId, _ => new SemaphoreSlim(1, 1));
            await parcelLock.WaitAsync(cancellationToken);
            try
            {
                // Re-verify under per-parcel lock: event must STILL be PENDING and parcel must have NO IN_PROGRESS run
                bool alreadyPumping = await _dbContext.IrrigationEvents
                    .AsNoTracking()
                    .AnyAsync(
                        e => e.ParcelId == candidate.ParcelId && e.Status == IrrigationEventConstants.StatusInProgress,
                        cancellationToken);

                if (alreadyPumping)
                {
                    continue;
                }

                var evt = await _dbContext.IrrigationEvents
                    .FirstOrDefaultAsync(
                        e => e.Id == candidate.Id && e.Status == IrrigationEventConstants.StatusPending,
                        cancellationToken);

                if (evt is null)
                {
                    // Concurrently aborted or started
                    continue;
                }

                if (!_mqttClientService.IsConnected)
                {
                    dispatchFailures++;
                    _logger.LogWarning(
                        "Deferring VALVE_TRIGGER_OPEN for event {EventId} (parcel {ParcelId}): MQTT broker not connected.",
                        evt.Id, evt.ParcelId);
                    continue;
                }

                var openCommand = BuildOpenCommand(evt);
                try
                {
                    await _mqttClientService.PublishValveCommandAsync(openCommand, cancellationToken);
                    evt.Status = IrrigationEventConstants.StatusInProgress;
                    evt.ActualStart = nowUtc;
                    await _dbContext.SaveChangesAsync(cancellationToken);
                    eventsOpened++;

                    _logger.LogInformation(
                        "Dispatched VALVE_TRIGGER_OPEN for event {EventId} (parcel {ParcelId}, Duration={DurationMin}m, Volume={VolumeL:F1}L).",
                        evt.Id, evt.ParcelId, evt.DurationMinutes, evt.WaterVolumeLiters);
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    dispatchFailures++;
                    _logger.LogWarning(
                        ex,
                        "Failed to publish VALVE_TRIGGER_OPEN for event {EventId} (parcel {ParcelId}); keeping PENDING for retry.",
                        evt.Id, evt.ParcelId);
                }
            }
            finally
            {
                parcelLock.Release();
            }
        }

        return new ValveCycleSummaryDto(eventsOpened, eventsCompleted, dispatchFailures);
    }

    /// <inheritdoc />
    public async Task<IrrigationStatusDto?> GetParcelIrrigationStatusAsync(
        Guid parcelId,
        CancellationToken cancellationToken = default)
    {
        var parcel = await _dbContext.Parcels
            .AsNoTracking()
            .Where(p => p.Id == parcelId)
            .Select(p => new { p.Id, p.SystemFlowRateLpm })
            .FirstOrDefaultAsync(cancellationToken);

        if (parcel is null)
        {
            return null;
        }

        // Targeted exact queries (never misses active/scheduled events behind >50 historical rows)
        var openOrPending = await _dbContext.IrrigationEvents
            .AsNoTracking()
            .Where(e =>
                e.ParcelId == parcelId &&
                (e.Status == IrrigationEventConstants.StatusInProgress ||
                 e.Status == IrrigationEventConstants.StatusPending))
            .ToListAsync(cancellationToken);

        var lastFinishedEntity = await _dbContext.IrrigationEvents
            .AsNoTracking()
            .Where(e =>
                e.ParcelId == parcelId &&
                (e.Status == IrrigationEventConstants.StatusCompleted ||
                 e.Status == IrrigationEventConstants.StatusAborted))
            .OrderByDescending(e => e.CompletedAt ?? e.MadeAt)
            .FirstOrDefaultAsync(cancellationToken);

        var inProgress = openOrPending
            .Where(e => e.Status == IrrigationEventConstants.StatusInProgress)
            .OrderByDescending(e => e.ActualStart ?? e.ScheduledStart)
            .FirstOrDefault();

        var pendingManual = openOrPending
            .Where(e =>
                e.Status == IrrigationEventConstants.StatusPending &&
                e.TriggerType == IrrigationEventConstants.TriggerManualOverride)
            .OrderBy(e => e.ScheduledStart)
            .FirstOrDefault();

        var activeEntity = inProgress ?? pendingManual;

        var nextScheduledEntity = openOrPending
            .Where(e =>
                e.Status == IrrigationEventConstants.StatusPending &&
                e.TriggerType != IrrigationEventConstants.TriggerManualOverride)
            .OrderBy(e => e.ScheduledStart)
            .FirstOrDefault();

        var nowUtc = DateTime.UtcNow;
        ValveState valveState;
        if (inProgress is not null)
        {
            double acceleration = Math.Clamp(_options.ValveDurationAccelerationFactor, 0.01, 3600.0);
            var startedAt = IrrigationSchedulingEngine.EnsureUtc(inProgress.ActualStart ?? inProgress.ScheduledStart);
            double elapsedMinutes = (nowUtc - startedAt).TotalMinutes * acceleration;
            valveState = elapsedMinutes >= inProgress.DurationMinutes ? ValveState.Stopping : ValveState.Pumping;
        }
        else if (pendingManual is not null)
        {
            valveState = ValveState.Opening;
        }
        else
        {
            valveState = ValveState.Closed;
        }

        return new IrrigationStatusDto
        {
            ValveState = valveState,
            FlowRateLpm = Math.Round(parcel.SystemFlowRateLpm, 2, MidpointRounding.AwayFromZero),
            ActiveEvent = activeEntity is not null ? IrrigationSchedulingEngine.MapToDto(activeEntity) : null,
            NextScheduledEvent = nextScheduledEntity is not null ? IrrigationSchedulingEngine.MapToDto(nextScheduledEntity) : null,
            LastEvent = lastFinishedEntity is not null ? IrrigationSchedulingEngine.MapToDto(lastFinishedEntity) : null,
            ServerTime = nowUtc
        };
    }

    /// <inheritdoc />
    public async Task<ValveOperationResult> StartManualIrrigationAsync(
        Guid parcelId,
        int durationMinutes,
        Guid? triggeredByUserId = null,
        CancellationToken cancellationToken = default)
    {
        if (!AllowedManualDurations.Contains(durationMinutes))
        {
            return new ValveOperationResult(
                ValveCommandOutcome.BadRequest,
                ErrorDetail: "Field 'durationMinutes' must be one of: 15, 30, 45, or 60.");
        }

        var parcelLock = ParcelValveLocks.GetOrAdd(parcelId, _ => new SemaphoreSlim(1, 1));
        await parcelLock.WaitAsync(cancellationToken);
        try
        {
            var parcel = await _dbContext.Parcels
                .AsNoTracking()
                .Where(p => p.Id == parcelId)
                .Select(p => new
                {
                    p.Id,
                    p.AreaHectares,
                    p.SystemFlowRateLpm,
                    p.IrrigationEfficiency
                })
                .FirstOrDefaultAsync(cancellationToken);

            if (parcel is null)
            {
                return new ValveOperationResult(
                    ValveCommandOutcome.NotFound,
                    ErrorDetail: $"Parcel with ID '{parcelId}' does not exist.");
            }

            bool hasActiveRun = await _dbContext.IrrigationEvents
                .AsNoTracking()
                .AnyAsync(e =>
                    e.ParcelId == parcelId &&
                    (e.Status == IrrigationEventConstants.StatusInProgress ||
                     (e.Status == IrrigationEventConstants.StatusPending &&
                      e.TriggerType == IrrigationEventConstants.TriggerManualOverride)),
                    cancellationToken);

            if (hasActiveRun)
            {
                return new ValveOperationResult(
                    ValveCommandOutcome.Conflict,
                    ErrorDetail: "An irrigation run is already active on this parcel.");
            }

            var nowUtc = DateTime.UtcNow;
            decimal flowRateLpm = parcel.SystemFlowRateLpm > 0m ? parcel.SystemFlowRateLpm : 100.00m;
            decimal efficiency = parcel.IrrigationEfficiency > 0m ? parcel.IrrigationEfficiency : 0.88m;
            decimal grossVolumeLiters = Math.Round(durationMinutes * flowRateLpm, 2, MidpointRounding.AwayFromZero);

            decimal areaSqm = parcel.AreaHectares > 0m
                ? parcel.AreaHectares * IrrigationSchedulingEngine.SquareMetersPerHectare
                : 10_000m;
            decimal deliveredDepthMm = Math.Clamp(
                Math.Round((grossVolumeLiters * efficiency) / areaSqm, 2, MidpointRounding.AwayFromZero),
                0.01m,
                IrrigationSchedulingEngine.MaxDeficitDepthMm);

            var evt = new IrrigationEvent
            {
                Id = Guid.NewGuid(),
                ParcelId = parcelId,
                TriggerType = IrrigationEventConstants.TriggerManualOverride,
                Status = IrrigationEventConstants.StatusPending,
                DeficitDepthMm = deliveredDepthMm,
                ScheduledStart = nowUtc,
                ActualStart = null,
                CompletedAt = null,
                DurationMinutes = durationMinutes,
                WaterVolumeLiters = Math.Min(grossVolumeLiters, IrrigationSchedulingEngine.MaxPersistableVolumeLiters),
                FlowRateLpm = Math.Min(flowRateLpm, IrrigationSchedulingEngine.MaxFlowRateLpm),
                Reason = ReasonManualOverride,
                TriggeredByUserId = triggeredByUserId,
                MadeAt = nowUtc
            };

            _dbContext.IrrigationEvents.Add(evt);
            await _dbContext.SaveChangesAsync(cancellationToken);

            if (_mqttClientService.IsConnected)
            {
                try
                {
                    await _mqttClientService.PublishValveCommandAsync(BuildOpenCommand(evt), cancellationToken);
                    evt.Status = IrrigationEventConstants.StatusInProgress;
                    evt.ActualStart = DateTime.UtcNow;
                    await _dbContext.SaveChangesAsync(cancellationToken);
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    _logger.LogWarning(
                        ex,
                        "Immediate MQTT dispatch failed for manual event {EventId}; leaving PENDING for ValveActuatorWorker retry.",
                        evt.Id);
                    _valveSignal.NotifyPendingWork();
                }
            }
            else
            {
                _valveSignal.NotifyPendingWork();
            }

            return new ValveOperationResult(ValveCommandOutcome.Success, IrrigationSchedulingEngine.MapToDto(evt));
        }
        finally
        {
            parcelLock.Release();
        }
    }

    /// <inheritdoc />
    public async Task<ValveOperationResult> AbortIrrigationEventAsync(
        Guid parcelId,
        Guid eventId,
        CancellationToken cancellationToken = default)
    {
        var parcelLock = ParcelValveLocks.GetOrAdd(parcelId, _ => new SemaphoreSlim(1, 1));
        await parcelLock.WaitAsync(cancellationToken);
        try
        {
            var evt = await _dbContext.IrrigationEvents
                .FirstOrDefaultAsync(e => e.Id == eventId && e.ParcelId == parcelId, cancellationToken);

            if (evt is null)
            {
                return new ValveOperationResult(
                    ValveCommandOutcome.NotFound,
                    ErrorDetail: $"Irrigation event '{eventId}' was not found for parcel '{parcelId}'.");
            }

            if (evt.Status == IrrigationEventConstants.StatusCompleted ||
                evt.Status == IrrigationEventConstants.StatusAborted)
            {
                return new ValveOperationResult(
                    ValveCommandOutcome.Conflict,
                    ErrorDetail: $"Irrigation event '{eventId}' has already finished (status: {evt.Status}).");
            }

            bool wasInProgress = evt.Status == IrrigationEventConstants.StatusInProgress;
            if (wasInProgress)
            {
                // Fail-safe abort: never falsely report ABORTED if VALVE_TRIGGER_CLOSE could not reach the broker
                bool closed = await TryPublishCloseCommandAsync(evt, ReasonOperatorAborted, cancellationToken);
                if (!closed)
                {
                    return new ValveOperationResult(
                        ValveCommandOutcome.ServiceUnavailable,
                        ErrorDetail: "Unable to dispatch VALVE_TRIGGER_CLOSE to MQTT broker. Valve may still be open; retry abort once broker reconnects.");
                }
            }

            evt.Status = IrrigationEventConstants.StatusAborted;
            evt.CompletedAt = DateTime.UtcNow;
            await _dbContext.SaveChangesAsync(cancellationToken);

            _logger.LogInformation(
                "Aborted irrigation event {EventId} for parcel {ParcelId} (wasInProgress={WasInProgress}).",
                evt.Id, evt.ParcelId, wasInProgress);

            return new ValveOperationResult(ValveCommandOutcome.Success, IrrigationSchedulingEngine.MapToDto(evt));
        }
        finally
        {
            parcelLock.Release();
        }
    }

    /// <inheritdoc />
    public async Task<ParcelTelemetrySeriesDto?> GetParcelTelemetrySeriesAsync(
        Guid parcelId,
        string window,
        CancellationToken cancellationToken = default)
    {
        var normalizedWindow = string.IsNullOrWhiteSpace(window) ? "7d" : window.Trim().ToLowerInvariant();
        if (normalizedWindow is not ("24h" or "7d" or "30d"))
        {
            throw new ArgumentException("Query parameter 'window' must be one of: '24h', '7d', or '30d'.", nameof(window));
        }

        var parcel = await _dbContext.Parcels
            .AsNoTracking()
            .Include(p => p.SoilProfile)
            .Include(p => p.Crop)
            .FirstOrDefaultAsync(p => p.Id == parcelId, cancellationToken);

        if (parcel is null)
        {
            return null;
        }

        var nowUtc = DateTime.UtcNow;
        var latestTelemetryTs = await _dbContext.SensorTelemetries
            .AsNoTracking()
            .Where(t => t.ParcelId == parcelId)
            .OrderByDescending(t => t.Timestamp)
            .Select(t => (DateTime?)t.Timestamp)
            .FirstOrDefaultAsync(cancellationToken);

        // Anchor the query horizon to the latest recorded telemetry when an accelerated virtual simulator
        // advances its internal clock ahead of wall-clock UTC; real-time sensors (<= nowUtc) keep nowUtc.
        var effectiveNowUtc = latestTelemetryTs.HasValue
            && IrrigationSchedulingEngine.EnsureUtc(latestTelemetryTs.Value) > nowUtc
            ? IrrigationSchedulingEngine.EnsureUtc(latestTelemetryTs.Value)
            : nowUtc;

        bool isHourly = normalizedWindow == "24h";
        string resolution = isHourly ? "hour" : "day";
        int lookbackDays = normalizedWindow switch
        {
            "24h" => 1,
            "7d" => 7,
            _ => 30
        };

        var windowStartUtc = isHourly
            ? new DateTime(effectiveNowUtc.Year, effectiveNowUtc.Month, effectiveNowUtc.Day, effectiveNowUtc.Hour, 0, 0, DateTimeKind.Utc).AddHours(-23)
            : new DateTime(effectiveNowUtc.Year, effectiveNowUtc.Month, effectiveNowUtc.Day, 0, 0, 0, DateTimeKind.Utc).AddDays(-(lookbackDays - 1));

        var startDate = DateOnly.FromDateTime(windowStartUtc);
        var todayUtc = DateOnly.FromDateTime(effectiveNowUtc);
        var forecastHorizonDate = todayUtc.AddDays(7);

        // 1. Bounded historical telemetry query ([windowStartUtc, effectiveNowUtc])
        var rawTelemetry = await _dbContext.SensorTelemetries
            .AsNoTracking()
            .Where(t => t.ParcelId == parcelId && t.Timestamp >= windowStartUtc && t.Timestamp <= effectiveNowUtc)
            .OrderBy(t => t.Timestamp)
            .Select(t => new { t.Timestamp, t.SoilMoisturePct })
            .ToListAsync(cancellationToken);

        // 2. Bounded weather_cache covering historical window + 7-day forecast
        var weatherRows = await _dbContext.WeatherCaches
            .AsNoTracking()
            .Where(w => w.ParcelId == parcelId && w.ForecastDate >= startDate && w.ForecastDate <= forecastHorizonDate)
            .OrderBy(w => w.ForecastDate)
            .ToListAsync(cancellationToken);

        var weatherByDate = weatherRows.ToDictionary(w => w.ForecastDate);

        // 3. Overlapping irrigation_events for window
        var windowEndUtc = effectiveNowUtc.AddDays(7);
        var eventsStartUtc = windowStartUtc < nowUtc.AddDays(-1) ? windowStartUtc : nowUtc.AddDays(-1);
        var overlappingEvents = await _dbContext.IrrigationEvents
            .AsNoTracking()
            .Where(e =>
                e.ParcelId == parcelId &&
                e.ScheduledStart <= windowEndUtc &&
                (e.CompletedAt == null || e.CompletedAt >= eventsStartUtc) &&
                (e.ActualStart != null ? e.ActualStart >= eventsStartUtc : e.ScheduledStart >= eventsStartUtc))
            .OrderBy(e => e.ScheduledStart)
            .ToListAsync(cancellationToken);

        SoilBoundsContractDto? soilContract = null;
        if (parcel.SoilProfile is not null)
        {
            var (fcPct, wpPct, satPct) = EfCoreSimulatorParcelSource.NormalizeSoilBounds(
                parcel.SoilProfile.FieldCapacityPct,
                parcel.SoilProfile.WiltingPointPct,
                parcel.SoilProfile.SaturationPct);
            soilContract = new SoilBoundsContractDto
            {
                FieldCapacityPct = Math.Round(fcPct, 1, MidpointRounding.AwayFromZero),
                WiltingPointPct = Math.Round(wpPct, 1, MidpointRounding.AwayFromZero),
                SaturationPct = Math.Round(satPct, 1, MidpointRounding.AwayFromZero),
                MadFraction = Math.Round(parcel.SoilProfile.MadThresholdPct, 2, MidpointRounding.AwayFromZero)
            };
        }

        decimal areaSqm = parcel.AreaHectares > 0m
            ? parcel.AreaHectares * IrrigationSchedulingEngine.SquareMetersPerHectare
            : 10_000m;
        decimal efficiency = parcel.IrrigationEfficiency > 0m ? parcel.IrrigationEfficiency : 0.88m;

        var irrigationByBucket = new Dictionary<DateTime, decimal>();
        foreach (var evt in overlappingEvents.Where(e =>
                     e.Status == IrrigationEventConstants.StatusCompleted ||
                     e.Status == IrrigationEventConstants.StatusInProgress))
        {
            var ts = IrrigationSchedulingEngine.EnsureUtc(evt.ActualStart ?? evt.ScheduledStart);
            var bucket = isHourly
                ? new DateTime(ts.Year, ts.Month, ts.Day, ts.Hour, 0, 0, DateTimeKind.Utc)
                : new DateTime(ts.Year, ts.Month, ts.Day, 0, 0, 0, DateTimeKind.Utc);
            decimal depthMm = evt.DeficitDepthMm > 0m
                ? evt.DeficitDepthMm
                : Math.Round((evt.WaterVolumeLiters * efficiency) / areaSqm, 2, MidpointRounding.AwayFromZero);

            irrigationByBucket[bucket] = irrigationByBucket.TryGetValue(bucket, out var existing)
                ? existing + depthMm
                : depthMm;
        }

        var points = new List<TelemetryChartPointDto>();
        decimal? latestObservedMoisture = null;

        if (isHourly)
        {
            var telemetryByHour = rawTelemetry
                .GroupBy(t =>
                {
                    var utc = IrrigationSchedulingEngine.EnsureUtc(t.Timestamp);
                    return new DateTime(utc.Year, utc.Month, utc.Day, utc.Hour, 0, 0, DateTimeKind.Utc);
                })
                .ToDictionary(g => g.Key, g => g.Last().SoilMoisturePct);

            for (int h = 0; h < 24; h++)
            {
                var bucketUtc = windowStartUtc.AddHours(h);
                decimal? moisture = telemetryByHour.TryGetValue(bucketUtc, out var m) ? m : null;
                if (moisture.HasValue)
                {
                    latestObservedMoisture = moisture.Value;
                }

                var date = DateOnly.FromDateTime(bucketUtc);
                decimal effectiveRain = weatherByDate.TryGetValue(date, out var w)
                    ? Math.Round(w.EffectivePrecipitationMm / 24m, 2, MidpointRounding.AwayFromZero)
                    : 0m;
                decimal irrigationMm = irrigationByBucket.TryGetValue(bucketUtc, out var irr) ? Math.Round(irr, 2) : 0m;

                points.Add(new TelemetryChartPointDto
                {
                    Timestamp = bucketUtc,
                    SoilMoisturePct = moisture,
                    EtcMm = null,
                    EffectiveRainMm = effectiveRain,
                    IrrigationMm = irrigationMm,
                    IsForecast = false
                });
            }
        }
        else
        {
            var telemetryByDay = rawTelemetry
                .GroupBy(t => DateOnly.FromDateTime(IrrigationSchedulingEngine.EnsureUtc(t.Timestamp)))
                .ToDictionary(g => g.Key, g => g.Last().SoilMoisturePct);

            for (int d = 0; d < lookbackDays; d++)
            {
                var date = startDate.AddDays(d);
                var bucketUtc = date.ToDateTime(TimeOnly.MinValue, DateTimeKind.Utc);
                decimal? moisture = telemetryByDay.TryGetValue(date, out var m) ? m : null;
                if (moisture.HasValue)
                {
                    latestObservedMoisture = moisture.Value;
                }

                decimal? etcMm = null;
                decimal effectiveRain = 0m;
                if (weatherByDate.TryGetValue(date, out var w))
                {
                    etcMm = ComputeDailyEtcSafe(parcel, date, w.Et0Mm);
                    effectiveRain = Math.Round(w.EffectivePrecipitationMm, 2, MidpointRounding.AwayFromZero);
                }

                decimal irrigationMm = irrigationByBucket.TryGetValue(bucketUtc, out var irr) ? Math.Round(irr, 2) : 0m;

                points.Add(new TelemetryChartPointDto
                {
                    Timestamp = bucketUtc,
                    SoilMoisturePct = moisture,
                    EtcMm = etcMm,
                    EffectiveRainMm = effectiveRain,
                    IrrigationMm = irrigationMm,
                    IsForecast = false
                });
            }

            if (parcel.SoilProfile is not null)
            {
                var futureWeather = weatherRows
                    .Where(w => w.ForecastDate > todayUtc)
                    .OrderBy(w => w.ForecastDate)
                    .ToList();

                if (futureWeather.Count > 0)
                {
                    decimal rootDepthM = ResolveRootDepthSafe(parcel, todayUtc);
                    decimal projectedDepletionMm = latestObservedMoisture.HasValue
                        ? _schedulingEngine.ComputeDepletionFromMoisturePct(parcel.SoilProfile, latestObservedMoisture.Value, rootDepthM)
                        : 0m;

                    foreach (var fw in futureWeather)
                    {
                        decimal fwRootDepthM = ResolveRootDepthSafe(parcel, fw.ForecastDate);
                        decimal fwEtcMm = ComputeDailyEtcSafe(parcel, fw.ForecastDate, fw.Et0Mm);

                        var balance = _schedulingEngine.ComputeDailyWaterBalance(
                            parcel.SoilProfile,
                            projectedDepletionMm,
                            fwEtcMm,
                            fw.PrecipitationMm,
                            irrigationMm: 0m,
                            fwRootDepthM,
                            parcel.AreaHectares > 0m ? parcel.AreaHectares : 1.0m,
                            efficiency,
                            parcel.SystemFlowRateLpm > 0m ? parcel.SystemFlowRateLpm : 100.0m);

                        projectedDepletionMm = balance.DepletionMm;
                        points.Add(new TelemetryChartPointDto
                        {
                            Timestamp = fw.ForecastDate.ToDateTime(TimeOnly.MinValue, DateTimeKind.Utc),
                            SoilMoisturePct = balance.EstimatedMoisturePct,
                            EtcMm = fwEtcMm,
                            EffectiveRainMm = balance.EffectivePrecipitationMm,
                            IrrigationMm = 0m,
                            IsForecast = true
                        });
                    }
                }
            }
        }

        return new ParcelTelemetrySeriesDto
        {
            ParcelId = parcelId,
            Window = normalizedWindow,
            Resolution = resolution,
            Soil = soilContract,
            Points = points,
            IrrigationEvents = overlappingEvents.Select(IrrigationSchedulingEngine.MapToDto).ToArray()
        };
    }

    private async Task<bool> TryPublishCloseCommandAsync(
        IrrigationEvent evt,
        string reason,
        CancellationToken cancellationToken)
    {
        if (!_mqttClientService.IsConnected)
        {
            _logger.LogWarning(
                "MQTT broker disconnected while closing irrigation event {EventId} (parcel {ParcelId}); VALVE_TRIGGER_CLOSE not sent.",
                evt.Id, evt.ParcelId);
            return false;
        }

        var closeCommand = new ValveActuationCommand
        {
            EventId = evt.Id,
            ParcelId = evt.ParcelId,
            Action = ValveActionConstants.TriggerClose,
            DurationSeconds = 0,
            TargetVolumeLiters = 0m,
            Reason = reason
        };

        try
        {
            await _mqttClientService.PublishValveCommandAsync(closeCommand, cancellationToken);
            return true;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogWarning(
                ex,
                "Failed to publish VALVE_TRIGGER_CLOSE for event {EventId} (parcel {ParcelId}).",
                evt.Id, evt.ParcelId);
            return false;
        }
    }

    private static ValveActuationCommand BuildOpenCommand(IrrigationEvent evt) => new()
    {
        EventId = evt.Id,
        ParcelId = evt.ParcelId,
        Action = ValveActionConstants.TriggerOpen,
        DurationSeconds = Math.Max(60, evt.DurationMinutes * 60),
        TargetVolumeLiters = evt.WaterVolumeLiters,
        Reason = string.IsNullOrWhiteSpace(evt.Reason)
            ? IrrigationEventConstants.ReasonMadExceededDeficitRecovery
            : evt.Reason
    };

    private decimal ComputeDailyEtcSafe(Parcel parcel, DateOnly date, decimal et0Mm)
    {
        try
        {
            if (parcel.Crop is not null && !string.IsNullOrWhiteSpace(parcel.Crop.CommonName))
            {
                return _phenologyService.CalculateCropEvapotranspiration(parcel.Crop.CommonName, parcel.PlantingDate, date, et0Mm);
            }
        }
        catch (Exception ex) when (ex is ArgumentException or KeyNotFoundException)
        {
        }

        decimal fallbackKc = parcel.KcCurrent > 0m ? parcel.KcCurrent : 0.60m;
        return Math.Round(fallbackKc * Math.Max(0m, et0Mm), 2, MidpointRounding.AwayFromZero);
    }

    private decimal ResolveRootDepthSafe(Parcel parcel, DateOnly date)
    {
        try
        {
            if (parcel.Crop is not null && !string.IsNullOrWhiteSpace(parcel.Crop.CommonName))
            {
                return _phenologyService.CalculateEffectiveRootDepthMeters(
                    parcel.Crop.CommonName,
                    parcel.PlantingDate,
                    date,
                    parcel.Crop.DefaultRootDepthMaxM);
            }
        }
        catch (Exception ex) when (ex is ArgumentException or KeyNotFoundException)
        {
        }

        return parcel.Crop?.DefaultRootDepthMaxM > 0m ? parcel.Crop.DefaultRootDepthMaxM : 0.60m;
    }
}
