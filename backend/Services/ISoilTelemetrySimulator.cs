namespace AgriTech.Api.Services;

/// <summary>
/// Live snapshot of a single virtual soil sensor node's current simulated registers.
/// </summary>
public sealed record SimulatedParcelSnapshotDto(
    Guid ParcelId,
    string ParcelName,
    string NodeId,
    decimal SoilMoisturePct,
    decimal SoilTemperatureC,
    decimal AmbientHumidityPct,
    decimal BatteryVoltage,
    decimal LastTickEtcMm,
    DateTimeOffset LastSimulatedAtUtc,
    bool IsValveActive = false);

/// <summary>
/// Diagnostic status snapshot for the Virtual Soil Sensor Telemetry Simulator (BACK-305 / BACK-306).
/// </summary>
public sealed record SimulatorStatusDto(
    bool Enabled,
    bool IsRunning,
    bool MqttPublisherConnected,
    DateTimeOffset SimulatedClockUtc,
    int SimulatedTickMinutes,
    int RealTickIntervalMs,
    int ActiveParcelCount,
    long TotalTicksExecuted,
    long TotalPacketsPublished,
    long TotalPublishFailures,
    IReadOnlyList<SimulatedParcelSnapshotDto> Parcels,
    int ActiveValveCount = 0);

/// <summary>
/// Summary returned by a single executed simulation tick.
/// </summary>
public sealed record SimulatorTickSummaryDto(
    DateTimeOffset TickStartUtc,
    DateTimeOffset TickEndUtc,
    int ParcelsProcessed,
    int PacketsPublished,
    int PublishFailures);

/// <summary>
/// Service contract exposing status, manual tick execution, and irrigation rebound hooks
/// on the background SoilTelemetrySimulatorWorker (BACK-305 / ready for TODO-306).
/// </summary>
public interface ISoilTelemetrySimulator
{
    /// <summary>
    /// Returns the live status and per-parcel sensor register snapshot of the simulator.
    /// </summary>
    SimulatorStatusDto GetStatus();

    /// <summary>
    /// Advances the internal virtual clock by one tick (SimulatedTickMinutes), updates all tracked parcels,
    /// and publishes sensor telemetry packets directly to Mosquitto.
    /// </summary>
    Task<SimulatorTickSummaryDto> ExecuteTickAsync(CancellationToken cancellationToken = default);

    /// <summary>
    /// Queues an irrigation water depth addition (mm) to be applied on the next simulation tick for a parcel.
    /// Enables BACK-306 valve actuation events to progressively rebound virtual soil moisture toward Field Capacity.
    /// </summary>
    bool QueueIrrigationRebound(Guid parcelId, decimal waterDepthMm);

    /// <summary>
    /// Activates an ongoing virtual valve watering session on a parcel upon receiving VALVE_TRIGGER_OPEN over MQTT (BACK-306).
    /// Subsequent simulator ticks progressively increase parcel soil moisture back toward Field Capacity.
    /// </summary>
    bool StartValveActuation(Guid parcelId, Guid eventId, int durationSeconds, decimal targetVolumeLiters);

    /// <summary>
    /// Stops an active virtual valve watering session on a parcel upon receiving VALVE_TRIGGER_CLOSE over MQTT (BACK-306).
    /// </summary>
    bool StopValveActuation(Guid parcelId, Guid? eventId = null);
}
