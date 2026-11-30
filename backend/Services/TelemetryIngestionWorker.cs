using System.Collections.Concurrent;
using System.Diagnostics;
using System.Threading.Channels;
using AgriTech.Api.Configuration;
using AgriTech.Api.Messaging;
using AgriTech.Api.Models.DTOs;
using Microsoft.Extensions.Options;

namespace AgriTech.Api.Services;

/// <summary>
/// Background batch ingestion consumer subscribing to agri/telemetry/# via IMqttClientService (BACK-306).
/// Coalesces incoming sensor packets inside a bounded Channel with a short micro-batch flush window
/// (default 10 ms) to guarantee &lt; 50 ms ingress-to-PostgreSQL persistence latency.
/// Decouples post-ingest FAO-56 MAD threshold evaluation onto a separate background loop so slow
/// agronomic DB queries never block the hot persistence reader thread.
/// </summary>
public sealed class TelemetryIngestionWorker : BackgroundService, ITelemetryIngestionService
{
    private readonly TelemetryIngestionOptions _options;
    private readonly IMqttClientService _mqttClientService;
    private readonly ITelemetryBatchWriter _batchWriter;
    private readonly IServiceScopeFactory _scopeFactory;
    private readonly IValveActuationSignal _valveSignal;
    private readonly ILogger<TelemetryIngestionWorker> _logger;
    private readonly Channel<QueuedTelemetryPacket> _channel;

    // Decoupled per-parcel latest-sample coalescer for asynchronous MAD threshold evaluation
    private readonly ConcurrentDictionary<Guid, PersistedParcelTelemetrySample> _pendingMadEvaluations = new();
    private readonly SemaphoreSlim _madEvalSignal = new(0, 1);

    private IDisposable? _mqttRegistration;
    private volatile bool _isRunning;
    private int _disposed;
    private long _totalMessagesReceived;
    private long _totalRowsPersisted;
    private long _totalMessagesDropped;
    private long _totalBatchesFlushed;
    private long _totalBatchErrors;
    private long _automatedEventsTriggered;
    private long _lastLatencyMicroseconds;
    private long _maxLatencyMicroseconds;
    private long _cumulativeLatencyMicroseconds;
    private long _latencySamplesCount;
    private long _lastBatchFlushedAtUtcTicks;

    public TelemetryIngestionWorker(
        IOptions<TelemetryIngestionOptions> options,
        IMqttClientService mqttClientService,
        ITelemetryBatchWriter batchWriter,
        IServiceScopeFactory scopeFactory,
        IValveActuationSignal valveSignal,
        ILogger<TelemetryIngestionWorker> logger)
    {
        _options = options?.Value ?? throw new ArgumentNullException(nameof(options));
        _mqttClientService = mqttClientService ?? throw new ArgumentNullException(nameof(mqttClientService));
        _batchWriter = batchWriter ?? throw new ArgumentNullException(nameof(batchWriter));
        _scopeFactory = scopeFactory ?? throw new ArgumentNullException(nameof(scopeFactory));
        _valveSignal = valveSignal ?? throw new ArgumentNullException(nameof(valveSignal));
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));

        int capacity = Math.Max(64, _options.ChannelCapacity);
        _channel = Channel.CreateBounded<QueuedTelemetryPacket>(new BoundedChannelOptions(capacity)
        {
            SingleReader = true,
            SingleWriter = false,
            FullMode = BoundedChannelFullMode.Wait
        });
    }

    /// <inheritdoc />
    public TelemetryIngestionStatusDto GetStatus()
    {
        long samples = Interlocked.Read(ref _latencySamplesCount);
        long cumulativeUs = Interlocked.Read(ref _cumulativeLatencyMicroseconds);
        long lastUs = Interlocked.Read(ref _lastLatencyMicroseconds);
        long maxUs = Interlocked.Read(ref _maxLatencyMicroseconds);
        long flushedTicks = Interlocked.Read(ref _lastBatchFlushedAtUtcTicks);

        return new TelemetryIngestionStatusDto(
            Enabled: _options.Enabled,
            IsRunning: _isRunning,
            PendingQueueDepth: _channel.Reader.CanCount ? _channel.Reader.Count : 0,
            TotalMessagesReceived: Interlocked.Read(ref _totalMessagesReceived),
            TotalRowsPersisted: Interlocked.Read(ref _totalRowsPersisted),
            TotalMessagesDropped: Interlocked.Read(ref _totalMessagesDropped),
            TotalBatchesFlushed: Interlocked.Read(ref _totalBatchesFlushed),
            TotalBatchErrors: Interlocked.Read(ref _totalBatchErrors),
            AutomatedEventsTriggered: Interlocked.Read(ref _automatedEventsTriggered),
            LastPersistenceLatencyMs: Math.Round(lastUs / 1000.0, 2),
            AveragePersistenceLatencyMs: samples > 0 ? Math.Round((cumulativeUs / (double)samples) / 1000.0, 2) : 0.0,
            MaxPersistenceLatencyMs: Math.Round(maxUs / 1000.0, 2),
            LastBatchFlushedAtUtc: flushedTicks > 0 ? new DateTime(flushedTicks, DateTimeKind.Utc) : null);
    }

    /// <inheritdoc />
    public async ValueTask EnqueueAsync(TelemetryMessageEnvelope envelope, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(envelope);

        var item = new QueuedTelemetryPacket(envelope, Stopwatch.GetTimestamp());
        if (_channel.Writer.TryWrite(item))
        {
            Interlocked.Increment(ref _totalMessagesReceived);
            return;
        }

        await _channel.Writer.WriteAsync(item, cancellationToken);
        Interlocked.Increment(ref _totalMessagesReceived);
    }

    public override Task StartAsync(CancellationToken cancellationToken)
    {
        if (_options.Enabled && _mqttRegistration is null)
        {
            // Register MQTT handler synchronously during StartAsync (before .NET 10 BackgroundService
            // dispatches ExecuteAsync onto the ThreadPool) so zero startup telemetry packets are missed.
            _mqttRegistration = _mqttClientService.RegisterTelemetryHandler(
                (envelope, ct) => EnqueueAsync(envelope, ct).AsTask());
        }

        return base.StartAsync(cancellationToken);
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        if (!_options.Enabled)
        {
            _logger.LogInformation("TelemetryIngestionWorker is disabled via configuration (TelemetryIngestion:Enabled = false).");
            return;
        }

        _isRunning = true;
        _mqttRegistration ??= _mqttClientService.RegisterTelemetryHandler(
            (envelope, ct) => EnqueueAsync(envelope, ct).AsTask());

        int maxBatchSize = Math.Clamp(_options.MaxBatchSize, 1, 512);
        int flushWindowMs = Math.Clamp(_options.BatchFlushWindowMs, 0, 1000);
        var batchBuffer = new List<QueuedTelemetryPacket>(maxBatchSize);

        // Launch decoupled background MAD evaluation loop so persistence SLA (< 50 ms) is never blocked
        Task madEvalTask = _options.EvaluateMadThresholdOnIngest
            ? RunMadEvaluationLoopAsync(stoppingToken)
            : Task.CompletedTask;

        _logger.LogInformation(
            "TelemetryIngestionWorker started (MaxBatchSize={MaxBatch}, FlushWindow={FlushMs}ms, EvaluateMad={EvalMad}).",
            maxBatchSize, flushWindowMs, _options.EvaluateMadThresholdOnIngest);

        try
        {
            var reader = _channel.Reader;
            while (await reader.WaitToReadAsync(stoppingToken))
            {
                batchBuffer.Clear();

                while (batchBuffer.Count < maxBatchSize && reader.TryRead(out var item))
                {
                    batchBuffer.Add(item);
                }

                // Single CancellationTokenSource allocation per coalescing window (zero per-packet allocation)
                if (batchBuffer.Count > 0 && batchBuffer.Count < maxBatchSize && flushWindowMs > 0)
                {
                    using var windowCts = CancellationTokenSource.CreateLinkedTokenSource(stoppingToken);
                    windowCts.CancelAfter(flushWindowMs);

                    while (batchBuffer.Count < maxBatchSize)
                    {
                        try
                        {
                            if (!await reader.WaitToReadAsync(windowCts.Token))
                            {
                                break;
                            }

                            while (batchBuffer.Count < maxBatchSize && reader.TryRead(out var extra))
                            {
                                batchBuffer.Add(extra);
                            }
                        }
                        catch (OperationCanceledException) when (!stoppingToken.IsCancellationRequested)
                        {
                            break;
                        }
                    }
                }

                if (batchBuffer.Count > 0)
                {
                    await ProcessBatchAsync(batchBuffer, stoppingToken);
                    batchBuffer.Clear();
                }
            }
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
            // Detach MQTT ingress and complete channel BEFORE draining so no new items race shutdown
            DetachMqttAndCompleteWriter();
            await DrainRemainingOnShutdownAsync(batchBuffer, maxBatchSize);
        }
        finally
        {
            DetachMqttAndCompleteWriter();
            try
            {
                await madEvalTask;
            }
            catch (OperationCanceledException)
            {
            }

            _isRunning = false;
            _logger.LogInformation("TelemetryIngestionWorker stopped cleanly.");
        }
    }

    internal async Task ProcessBatchAsync(
        IReadOnlyList<QueuedTelemetryPacket> queuedItems,
        CancellationToken cancellationToken)
    {
        var envelopes = new TelemetryMessageEnvelope[queuedItems.Count];
        long oldestIngressTimestamp = long.MaxValue;

        for (int i = 0; i < queuedItems.Count; i++)
        {
            envelopes[i] = queuedItems[i].Envelope;
            if (queuedItems[i].IngressTimestamp < oldestIngressTimestamp)
            {
                oldestIngressTimestamp = queuedItems[i].IngressTimestamp;
            }
        }

        TelemetryBatchWriteResult writeResult;
        try
        {
            writeResult = await _batchWriter.PersistBatchAsync(envelopes, cancellationToken);

            var elapsedMs = Stopwatch.GetElapsedTime(oldestIngressTimestamp).TotalMilliseconds;
            long latencyUs = Math.Max(1L, (long)(elapsedMs * 1000.0));

            Interlocked.Add(ref _totalRowsPersisted, writeResult.PersistedCount);
            Interlocked.Add(ref _totalMessagesDropped, writeResult.DroppedCount);
            Interlocked.Increment(ref _totalBatchesFlushed);
            Interlocked.Exchange(ref _lastLatencyMicroseconds, latencyUs);
            Interlocked.Add(ref _cumulativeLatencyMicroseconds, latencyUs);
            Interlocked.Increment(ref _latencySamplesCount);
            UpdateMaxLatency(latencyUs);
            Interlocked.Exchange(ref _lastBatchFlushedAtUtcTicks, DateTime.UtcNow.Ticks);

            if (elapsedMs >= 50.0)
            {
                _logger.LogWarning(
                    "Telemetry batch persistence latency ({LatencyMs:F2} ms) exceeded 50 ms SLA for {Count} rows.",
                    elapsedMs, writeResult.PersistedCount);
            }
            else
            {
                _logger.LogDebug(
                    "Persisted {Count} sensor_telemetry rows in {LatencyMs:F2} ms (dropped={Dropped}).",
                    writeResult.PersistedCount, elapsedMs, writeResult.DroppedCount);
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            Interlocked.Increment(ref _totalBatchErrors);
            _logger.LogError(ex, "Failed to persist telemetry batch of {Count} messages.", queuedItems.Count);
            return;
        }

        // Non-blocking enqueue to background MAD evaluation loop (keeps hot ingestion thread strictly < 50 ms)
        if (_options.EvaluateMadThresholdOnIngest && writeResult.LatestPerParcel.Count > 0)
        {
            foreach (var sample in writeResult.LatestPerParcel)
            {
                _pendingMadEvaluations[sample.ParcelId] = sample;
            }

            SignalMadEvaluation();
        }
    }

    private async Task RunMadEvaluationLoopAsync(CancellationToken stoppingToken)
    {
        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                await _madEvalSignal.WaitAsync(stoppingToken);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                break;
            }
            catch (ObjectDisposedException)
            {
                break;
            }

            var samples = new List<PersistedParcelTelemetrySample>();
            foreach (var parcelId in _pendingMadEvaluations.Keys.ToArray())
            {
                if (_pendingMadEvaluations.TryRemove(parcelId, out var sample))
                {
                    samples.Add(sample);
                }
            }

            if (samples.Count > 0)
            {
                await EvaluateThresholdsForPersistedParcelsAsync(samples, stoppingToken);
            }
        }
    }

    private async Task EvaluateThresholdsForPersistedParcelsAsync(
        IReadOnlyList<PersistedParcelTelemetrySample> samples,
        CancellationToken cancellationToken)
    {
        try
        {
            using var scope = _scopeFactory.CreateScope();
            var schedulingEngine = scope.ServiceProvider.GetRequiredService<IIrrigationSchedulingEngine>();

            bool anyEventCreated = false;
            foreach (var sample in samples)
            {
                cancellationToken.ThrowIfCancellationRequested();
                try
                {
                    // Evaluate instantaneous sensor-measured depletion (Et0MmOverride = 0 prevents double-counting
                    // an extra full day of ETc on top of live hourly sensor moisture readings)
                    var eval = await schedulingEngine.EvaluateAndScheduleParcelAsync(
                        sample.ParcelId,
                        new ParcelIrrigationEvaluationRequestDto
                        {
                            TargetDate = DateOnly.FromDateTime(sample.TimestampUtc),
                            Et0MmOverride = 0m,
                            PrecipitationMmOverride = 0m,
                            ScheduledStartUtc = DateTime.UtcNow
                        },
                        cancellationToken);

                    if (eval is not null && eval.EventCreated)
                    {
                        anyEventCreated = true;
                        Interlocked.Increment(ref _automatedEventsTriggered);
                        _logger.LogInformation(
                            "Automated MAD deficit threshold tripped for parcel {ParcelId} (VWC={Vwc:F2}% -> Event={EventId}). Waking ValveActuatorWorker.",
                            sample.ParcelId, sample.SoilMoisturePct, eval.ScheduledEvent?.Id);
                    }
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    _logger.LogDebug(
                        ex,
                        "Skipped automated MAD evaluation after telemetry ingest for parcel {ParcelId}.",
                        sample.ParcelId);
                }
            }

            if (anyEventCreated)
            {
                _valveSignal.NotifyPendingWork();
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Error during post-ingest MAD threshold evaluation.");
        }
    }

    private async Task DrainRemainingOnShutdownAsync(List<QueuedTelemetryPacket> buffer, int maxBatchSize)
    {
        using var shutdownCts = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        try
        {
            // Flush any already-read items sitting in batchBuffer FIRST (zero data loss on coalescing-window cancel)
            if (buffer.Count > 0)
            {
                await ProcessBatchAsync(buffer, shutdownCts.Token);
                buffer.Clear();
            }

            while (true)
            {
                buffer.Clear();
                while (buffer.Count < maxBatchSize && _channel.Reader.TryRead(out var item))
                {
                    buffer.Add(item);
                }

                if (buffer.Count == 0)
                {
                    break;
                }

                await ProcessBatchAsync(buffer, shutdownCts.Token);
            }
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Could not drain all remaining telemetry packets during shutdown.");
        }
    }

    private void DetachMqttAndCompleteWriter()
    {
        Interlocked.Exchange(ref _mqttRegistration, null)?.Dispose();
        _channel.Writer.TryComplete();
    }

    private void SignalMadEvaluation()
    {
        if (Volatile.Read(ref _disposed) != 0)
        {
            return;
        }

        try
        {
            if (_madEvalSignal.CurrentCount == 0)
            {
                _madEvalSignal.Release();
            }
        }
        catch (SemaphoreFullException)
        {
        }
        catch (ObjectDisposedException)
        {
        }
    }

    private void UpdateMaxLatency(long candidateUs)
    {
        long current;
        while (candidateUs > (current = Interlocked.Read(ref _maxLatencyMicroseconds)))
        {
            if (Interlocked.CompareExchange(ref _maxLatencyMicroseconds, candidateUs, current) == current)
            {
                break;
            }
        }
    }

    public override void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }

        DetachMqttAndCompleteWriter();
        _madEvalSignal.Dispose();
        base.Dispose();
    }

    internal readonly record struct QueuedTelemetryPacket(
        TelemetryMessageEnvelope Envelope,
        long IngressTimestamp);
}
