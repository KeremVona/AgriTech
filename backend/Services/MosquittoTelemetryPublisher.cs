using AgriTech.Api.Configuration;
using AgriTech.Api.Messaging;
using Microsoft.Extensions.Options;
using MQTTnet;
using MQTTnet.Formatter;
using MQTTnet.Protocol;

namespace AgriTech.Api.Services;

/// <summary>
/// MQTTnet v5 publisher pushing virtual soil sensor telemetry packets directly to Eclipse Mosquitto
/// on topic agri/telemetry/{parcelId} using the least-privilege 'agritech_simulator' credentials (BACK-305).
/// Reuses a single long-lived MQTT TCP connection across 24-hour+ simulation loops to avoid socket/memory leaks.
/// </summary>
public sealed class MosquittoTelemetryPublisher : ISimulatorMqttPublisher
{
    private readonly SoilSimulatorOptions _options;
    private readonly ILogger<MosquittoTelemetryPublisher> _logger;
    private readonly IMqttClient _mqttClient;
    private readonly SemaphoreSlim _connectLock = new(1, 1);

    private long _publishedPacketCount;
    private int _consecutiveFailures;
    private long _nextConnectAttemptUtcTicks;
    private int _isShuttingDown;
    private int _disposed;

    public MosquittoTelemetryPublisher(
        IOptions<SoilSimulatorOptions> options,
        ILogger<MosquittoTelemetryPublisher> logger)
        : this(options, logger, new MqttClientFactory().CreateMqttClient())
    {
    }

    internal MosquittoTelemetryPublisher(
        IOptions<SoilSimulatorOptions> options,
        ILogger<MosquittoTelemetryPublisher> logger,
        IMqttClient mqttClient)
    {
        _options = options?.Value ?? throw new ArgumentNullException(nameof(options));
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
        _mqttClient = mqttClient ?? throw new ArgumentNullException(nameof(mqttClient));
    }

    /// <inheritdoc />
    public bool IsConnected =>
        Volatile.Read(ref _disposed) == 0 &&
        Volatile.Read(ref _isShuttingDown) == 0 &&
        _mqttClient.IsConnected;

    /// <inheritdoc />
    public long PublishedPacketCount => Interlocked.Read(ref _publishedPacketCount);

    internal MqttClientOptions BuildClientOptions()
    {
        var builder = new MqttClientOptionsBuilder()
            .WithClientId(_options.ClientId)
            .WithTcpServer(_options.MqttHost, _options.MqttPort)
            .WithProtocolVersion(MqttProtocolVersion.V500)
            .WithCleanSession(true)
            .WithSessionExpiryInterval(0)
            .WithKeepAlivePeriod(TimeSpan.FromSeconds(Math.Max(5, _options.KeepAliveSeconds)))
            .WithTimeout(TimeSpan.FromSeconds(Math.Max(2, _options.ConnectTimeoutSeconds)));

        if (!string.IsNullOrEmpty(_options.Username))
        {
            builder.WithCredentials(_options.Username, _options.Password);
        }

        if (_options.UseTls)
        {
            builder.WithTlsOptions(tls => tls.UseTls(true));
        }

        return builder.Build();
    }

    /// <inheritdoc />
    public async Task<bool> EnsureConnectedAsync(CancellationToken cancellationToken = default)
    {
        if (IsStopped())
        {
            return false;
        }

        if (_mqttClient.IsConnected)
        {
            return true;
        }

        var nextAllowedTicks = Interlocked.Read(ref _nextConnectAttemptUtcTicks);
        if (nextAllowedTicks > 0 && DateTime.UtcNow.Ticks < nextAllowedTicks)
        {
            return false;
        }

        bool lockAcquired = false;
        try
        {
            await _connectLock.WaitAsync(cancellationToken);
            lockAcquired = true;

            if (IsStopped())
            {
                return false;
            }

            if (_mqttClient.IsConnected)
            {
                return true;
            }

            nextAllowedTicks = Interlocked.Read(ref _nextConnectAttemptUtcTicks);
            if (nextAllowedTicks > 0 && DateTime.UtcNow.Ticks < nextAllowedTicks)
            {
                return false;
            }

            if (!string.IsNullOrEmpty(_options.Username) && string.IsNullOrEmpty(_options.Password))
            {
                _logger.LogWarning(
                    "SoilSimulator:Password is empty for configured simulator user '{Username}'. Set SoilSimulator__Password via environment variables or User Secrets.",
                    _options.Username);
            }

            var clientOptions = BuildClientOptions();
            var result = await _mqttClient.ConnectAsync(clientOptions, cancellationToken);
            if (result.ResultCode != MqttClientConnectResultCode.Success)
            {
                ScheduleReconnectBackoff($"Broker rejected simulator connection: {result.ResultCode} ({result.ReasonString})");
                return false;
            }

            // If shutdown began while ConnectAsync was in flight, disconnect immediately to avoid an orphaned socket
            if (IsStopped())
            {
                await TryDisconnectQuietlyAsync();
                return false;
            }

            Interlocked.Exchange(ref _consecutiveFailures, 0);
            Interlocked.Exchange(ref _nextConnectAttemptUtcTicks, 0);
            _logger.LogInformation(
                "Virtual soil simulator connected to Mosquitto {Host}:{Port} as ClientId='{ClientId}' (User='{User}').",
                _options.MqttHost, _options.MqttPort, _options.ClientId, _options.Username);
            return true;
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            return false;
        }
        catch (ObjectDisposedException)
        {
            return false;
        }
        catch (Exception ex)
        {
            ScheduleReconnectBackoff($"Failed to connect simulator to {_options.MqttHost}:{_options.MqttPort}", ex);
            return false;
        }
        finally
        {
            if (lockAcquired)
            {
                SafeReleaseLock();
            }
        }
    }

    /// <inheritdoc />
    public async Task<bool> PublishTelemetryAsync(SensorTelemetryMessage telemetry, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(telemetry);
        if (telemetry.ParcelId == Guid.Empty)
        {
            throw new ArgumentException("SensorTelemetryMessage.ParcelId cannot be empty.", nameof(telemetry));
        }

        if (string.IsNullOrWhiteSpace(telemetry.NodeId))
        {
            throw new ArgumentException("SensorTelemetryMessage.NodeId is required.", nameof(telemetry));
        }

        if (telemetry.Timestamp == default)
        {
            throw new ArgumentException("SensorTelemetryMessage.Timestamp is required.", nameof(telemetry));
        }

        if (IsStopped())
        {
            return false;
        }

        if (!await EnsureConnectedAsync(cancellationToken))
        {
            return false;
        }

        var topic = MqttTopics.TelemetryForParcel(telemetry.ParcelId);
        var json = MqttMessageSerializer.Serialize(telemetry);

        var message = new MqttApplicationMessageBuilder()
            .WithTopic(topic)
            .WithPayload(json)
            .WithQualityOfServiceLevel(MqttQualityOfServiceLevel.AtLeastOnce)
            .WithRetainFlag(false)
            .WithContentType("application/json")
            .Build();

        try
        {
            var result = await _mqttClient.PublishAsync(message, cancellationToken);
            if (!result.IsSuccess)
            {
                _logger.LogWarning(
                    "Mosquitto rejected simulator telemetry publish to '{Topic}' (ReasonCode={Code}, Reason='{Reason}').",
                    topic, result.ReasonCode, result.ReasonString);
                return false;
            }

            Interlocked.Increment(ref _publishedPacketCount);
            _logger.LogDebug(
                "Simulated telemetry published to '{Topic}': VWC={Vwc:F2}%, Temp={Temp:F2}°C, RH={Rh:F1}%, Batt={Batt:F2}V.",
                topic, telemetry.SoilMoisturePct, telemetry.SoilTemperatureC, telemetry.AmbientHumidityPct, telemetry.BatteryVoltage);
            return true;
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            return false;
        }
        catch (ObjectDisposedException)
        {
            return false;
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Error publishing simulated telemetry packet to '{Topic}'.", topic);
            return false;
        }
    }

    /// <inheritdoc />
    public async Task DisconnectAsync(CancellationToken cancellationToken = default)
    {
        Interlocked.Exchange(ref _isShuttingDown, 1);

        if (Volatile.Read(ref _disposed) != 0)
        {
            return;
        }

        bool lockAcquired = false;
        try
        {
            using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            timeoutCts.CancelAfter(TimeSpan.FromSeconds(5));

            lockAcquired = await _connectLock.WaitAsync(TimeSpan.FromSeconds(5), timeoutCts.Token);
            if (!_mqttClient.IsConnected)
            {
                return;
            }

            var disconnectOptions = new MqttClientDisconnectOptionsBuilder()
                .WithReason(MqttClientDisconnectOptionsReason.NormalDisconnection)
                .Build();
            await _mqttClient.DisconnectAsync(disconnectOptions, timeoutCts.Token);
            _logger.LogInformation("Virtual soil simulator disconnected cleanly from Mosquitto.");
        }
        catch (ObjectDisposedException)
        {
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Error during graceful simulator MQTT disconnect.");
        }
        finally
        {
            if (lockAcquired)
            {
                SafeReleaseLock();
            }
        }
    }

    private async Task TryDisconnectQuietlyAsync()
    {
        if (!_mqttClient.IsConnected)
        {
            return;
        }

        try
        {
            using var timeoutCts = new CancellationTokenSource(TimeSpan.FromSeconds(3));
            var disconnectOptions = new MqttClientDisconnectOptionsBuilder()
                .WithReason(MqttClientDisconnectOptionsReason.NormalDisconnection)
                .Build();
            await _mqttClient.DisconnectAsync(disconnectOptions, timeoutCts.Token);
        }
        catch
        {
        }
    }

    private void ScheduleReconnectBackoff(string reason, Exception? ex = null)
    {
        int attempt = Interlocked.Increment(ref _consecutiveFailures);
        var delay = MqttReconnectBackoff.ComputeDelay(
            attempt,
            _options.ReconnectInitialDelaySeconds,
            _options.ReconnectMaxDelaySeconds);

        Interlocked.Exchange(ref _nextConnectAttemptUtcTicks, DateTime.UtcNow.Add(delay).Ticks);

        if (ex is not null)
        {
            _logger.LogWarning(ex, "{Reason} (attempt #{Attempt}). Backing off for {DelaySeconds:F1}s.", reason, attempt, delay.TotalSeconds);
        }
        else
        {
            _logger.LogWarning("{Reason} (attempt #{Attempt}). Backing off for {DelaySeconds:F1}s.", reason, attempt, delay.TotalSeconds);
        }
    }

    private bool IsStopped() => Volatile.Read(ref _disposed) != 0 || Volatile.Read(ref _isShuttingDown) != 0;

    private void SafeReleaseLock()
    {
        try { _connectLock.Release(); } catch (ObjectDisposedException) { }
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }

        Interlocked.Exchange(ref _isShuttingDown, 1);
        _mqttClient.Dispose();
        _connectLock.Dispose();
    }
}
