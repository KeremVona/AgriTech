using AgriTech.Api.Messaging;

namespace AgriTech.Api.Services;

/// <summary>
/// Summary of a single persisted telemetry micro-batch.
/// </summary>
public sealed record TelemetryBatchWriteResult(
    int PersistedCount,
    int DroppedCount,
    IReadOnlyList<PersistedParcelTelemetrySample> LatestPerParcel);

/// <summary>
/// Latest persisted moisture reading per parcel in a flushed batch, used for post-persist MAD threshold checks.
/// </summary>
public sealed record PersistedParcelTelemetrySample(
    Guid ParcelId,
    decimal SoilMoisturePct,
    DateTime TimestampUtc);

/// <summary>
/// Persistence abstraction for batch-inserting incoming MQTT sensor telemetry envelopes into PostgreSQL sensor_telemetry (BACK-306).
/// </summary>
public interface ITelemetryBatchWriter
{
    /// <summary>
    /// Persists a micro-batch of telemetry envelopes into sensor_telemetry in a single database transaction.
    /// Auto-provisions virtual SensorNode records on cache miss and drops envelopes targeting unknown parcels.
    /// </summary>
    Task<TelemetryBatchWriteResult> PersistBatchAsync(
        IReadOnlyList<TelemetryMessageEnvelope> batch,
        CancellationToken cancellationToken = default);
}
