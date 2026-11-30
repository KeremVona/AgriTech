using AgriTech.Api.Messaging;

namespace AgriTech.Api.Services;

/// <summary>
/// Dedicated MQTT telemetry publisher contract for the Virtual Soil Sensor Simulator (BACK-305).
/// Uses the least-privilege 'agritech_simulator' Mosquitto identity to publish directly to
/// agri/telemetry/{parcelId} without violating 'agritech_backend' read-only telemetry ACLs.
/// </summary>
public interface ISimulatorMqttPublisher : IDisposable
{
    /// <summary>
    /// True when the simulator publisher client is currently connected to Mosquitto.
    /// </summary>
    bool IsConnected { get; }

    /// <summary>
    /// Total number of sensor telemetry packets successfully acknowledged by Mosquitto.
    /// </summary>
    long PublishedPacketCount { get; }

    /// <summary>
    /// Ensures the simulator client is connected to Mosquitto (respecting reconnect backoff).
    /// Returns true if connected and ready to publish.
    /// </summary>
    Task<bool> EnsureConnectedAsync(CancellationToken cancellationToken = default);

    /// <summary>
    /// Publishes a standardized SensorTelemetryMessage with QoS 1 directly to agri/telemetry/{parcelId}.
    /// Returns true when the broker acknowledges the publish; returns false if broker is temporarily unavailable.
    /// </summary>
    Task<bool> PublishTelemetryAsync(SensorTelemetryMessage telemetry, CancellationToken cancellationToken = default);

    /// <summary>
    /// Registers an asynchronous handler invoked whenever a valid ValveActuationCommand arrives on
    /// agri/actuator/+/valve (BACK-306 virtual soil response loop). Dispose the handle to unregister.
    /// </summary>
    IDisposable RegisterValveCommandHandler(Func<ValveActuationCommand, CancellationToken, Task> handler);

    /// <summary>
    /// Gracefully disconnects the simulator client from Mosquitto during host shutdown.
    /// </summary>
    Task DisconnectAsync(CancellationToken cancellationToken = default);
}
