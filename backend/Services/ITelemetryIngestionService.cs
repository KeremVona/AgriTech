using AgriTech.Api.Messaging;

namespace AgriTech.Api.Services;

/// <summary>
/// Live diagnostic metrics snapshot for the Telemetry Ingestion Consumer (BACK-306).
/// Tracks batch throughput and measured ingress-to-PostgreSQL commit latency (&lt; 50 ms SLA).
/// </summary>
public sealed record TelemetryIngestionStatusDto(
    bool Enabled,
    bool IsRunning,
    int PendingQueueDepth,
    long TotalMessagesReceived,
    long TotalRowsPersisted,
    long TotalMessagesDropped,
    long TotalBatchesFlushed,
    long TotalBatchErrors,
    long AutomatedEventsTriggered,
    double LastPersistenceLatencyMs,
    double AveragePersistenceLatencyMs,
    double MaxPersistenceLatencyMs,
    DateTime? LastBatchFlushedAtUtc);

/// <summary>
/// Service contract for the background MQTT telemetry batch ingestion consumer (BACK-306).
/// </summary>
public interface ITelemetryIngestionService
{
    /// <summary>
    /// Returns live ingestion throughput and measured persistence latency metrics.
    /// </summary>
    TelemetryIngestionStatusDto GetStatus();

    /// <summary>
    /// Enqueues a telemetry envelope for low-latency batch persistence.
    /// </summary>
    ValueTask EnqueueAsync(TelemetryMessageEnvelope envelope, CancellationToken cancellationToken = default);
}
