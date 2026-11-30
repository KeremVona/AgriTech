namespace AgriTech.Api.Configuration;

/// <summary>
/// Configuration options for the Telemetry Ingestion Consumer &amp; Valve Actuator Controller (BACK-306).
/// Controls micro-batching latency (&lt; 50 ms target), bounded queue capacity, MAD threshold triggering,
/// and background valve lifecycle polling.
/// </summary>
public class TelemetryIngestionOptions
{
    public const string SectionName = "TelemetryIngestion";

    /// <summary>
    /// Enables or disables background MQTT telemetry ingestion into PostgreSQL. Default is true.
    /// </summary>
    public bool Enabled { get; set; } = true;

    /// <summary>
    /// Enables or disables the background valve actuation supervisor loop (PENDING -&gt; IN_PROGRESS -&gt; COMPLETED).
    /// Default is true.
    /// </summary>
    public bool ValveActuatorEnabled { get; set; } = true;

    /// <summary>
    /// Maximum number of telemetry envelopes buffered in the bounded ingestion channel before backpressure applies.
    /// Default is 2048.
    /// </summary>
    public int ChannelCapacity { get; set; } = 2048;

    /// <summary>
    /// Maximum number of telemetry rows written in a single PostgreSQL batch SaveChangesAsync call.
    /// Default is 64.
    /// </summary>
    public int MaxBatchSize { get; set; } = 64;

    /// <summary>
    /// Maximum micro-batch coalescing window in milliseconds before flushing to PostgreSQL.
    /// Kept low (default 10 ms) so individual MQTT packets persist well under the 50 ms latency SLA.
    /// </summary>
    public int BatchFlushWindowMs { get; set; } = 10;

    /// <summary>
    /// Polling interval in milliseconds for the valve lifecycle worker when no immediate trigger signal arrives.
    /// Default is 1000 ms (1 second).
    /// </summary>
    public int ValvePollIntervalMs { get; set; } = 1000;

    /// <summary>
    /// When true, automatically evaluates FAO-56 MAD depletion thresholds after persisting telemetry batches
    /// and schedules PENDING AUTOMATED_DEFICIT irrigation events when D_r &gt;= RAW.
    /// </summary>
    public bool EvaluateMadThresholdOnIngest { get; set; } = true;

    /// <summary>
    /// Time acceleration multiplier for valve open duration completion checks (1.0 = real wall-clock minutes).
    /// Override in development/testing (e.g., 60.0 makes a 30-minute run complete in 30 seconds).
    /// </summary>
    public double ValveDurationAccelerationFactor { get; set; } = 1.0;

    /// <summary>
    /// Maximum number of cached (parcelId, hardwareUid) -&gt; sensorNodeId resolution entries retained in memory.
    /// Prevents unbounded cache growth over long uptimes. Default is 4096.
    /// </summary>
    public int MaxNodeCacheEntries { get; set; } = 4096;
}
