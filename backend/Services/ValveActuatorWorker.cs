using AgriTech.Api.Configuration;
using Microsoft.Extensions.Options;

namespace AgriTech.Api.Services;

/// <summary>
/// Background hosted supervisor for valve actuation lifecycle transitions (BACK-306).
/// Wakes up immediately upon IValveActuationSignal notifications (MAD threshold trip or manual override)
/// and also runs a periodic sweep (default 1s) to transition PENDING -&gt; IN_PROGRESS -&gt; COMPLETED
/// while dispatching VALVE_TRIGGER_OPEN and VALVE_TRIGGER_CLOSE commands over MQTT.
/// </summary>
public sealed class ValveActuatorWorker : BackgroundService
{
    private readonly TelemetryIngestionOptions _options;
    private readonly IServiceScopeFactory _scopeFactory;
    private readonly IValveActuationSignal _signal;
    private readonly ILogger<ValveActuatorWorker> _logger;

    public ValveActuatorWorker(
        IOptions<TelemetryIngestionOptions> options,
        IServiceScopeFactory scopeFactory,
        IValveActuationSignal signal,
        ILogger<ValveActuatorWorker> logger)
    {
        _options = options?.Value ?? throw new ArgumentNullException(nameof(options));
        _scopeFactory = scopeFactory ?? throw new ArgumentNullException(nameof(scopeFactory));
        _signal = signal ?? throw new ArgumentNullException(nameof(signal));
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        if (!_options.ValveActuatorEnabled)
        {
            _logger.LogInformation("ValveActuatorWorker is disabled via configuration (TelemetryIngestion:ValveActuatorEnabled = false).");
            return;
        }

        var pollInterval = TimeSpan.FromMilliseconds(Math.Max(100, _options.ValvePollIntervalMs));
        _logger.LogInformation(
            "ValveActuatorWorker started (PollInterval={PollMs}ms, Acceleration={Accel}x).",
            pollInterval.TotalMilliseconds, _options.ValveDurationAccelerationFactor);

        try
        {
            // Small initial pause so MQTT broker client establishes its initial connection
            await Task.Delay(TimeSpan.FromMilliseconds(500), stoppingToken);

            while (!stoppingToken.IsCancellationRequested)
            {
                await RunCycleSafeAsync(stoppingToken);
                await _signal.WaitAsync(pollInterval, stoppingToken);
            }
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
            _logger.LogInformation("ValveActuatorWorker stopping gracefully.");
        }
    }

    private async Task RunCycleSafeAsync(CancellationToken stoppingToken)
    {
        try
        {
            using var scope = _scopeFactory.CreateScope();
            var actuatorService = scope.ServiceProvider.GetRequiredService<IValveActuatorService>();
            await actuatorService.ProcessLifecycleCycleAsync(cancellationToken: stoppingToken);
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Error during ValveActuatorWorker lifecycle cycle; will retry on next poll.");
        }
    }
}
