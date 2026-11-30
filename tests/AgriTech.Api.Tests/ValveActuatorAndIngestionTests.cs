using System.Buffers;
using System.Collections.Concurrent;
using System.Text;
using System.Text.Json;
using AgriTech.Api.Configuration;
using AgriTech.Api.Controllers;
using AgriTech.Api.Messaging;
using AgriTech.Api.Models;
using AgriTech.Api.Models.DTOs;
using AgriTech.Api.Services;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.FileProviders;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using MQTTnet;
using MQTTnet.Diagnostics.PacketInspection;
using MQTTnet.Protocol;
using Xunit;

namespace AgriTech.Api.Tests;

public class ValveActuatorAndIngestionTests
{
    // ─────────────────────────────────────────────────────────────────────────
    // 1. Telemetry Batch Ingestion Consumer (< 50 ms Latency + Decoupled MAD)
    // ─────────────────────────────────────────────────────────────────────────

    [Fact]
    public async Task TelemetryIngestionWorker_BatchesMessagesUnder50msEvenWhenMadEvaluationIsSlow()
    {
        var parcelId = Guid.NewGuid();
        var fakeMqtt = new FakeMqttClientService();
        var batchWriter = new InMemoryTelemetryBatchWriter();
        using var valveSignal = new ValveActuationSignal();
        // Deliberately slow MAD evaluator (150 ms) proves decoupled background loop never blocks < 50 ms persistence SLA
        var fakeScheduler = new TriggeringSchedulingEngine(triggerEvent: true, simulatedDelayMs: 150);

        var services = new ServiceCollection();
        services.AddScoped<IIrrigationSchedulingEngine>(_ => fakeScheduler);
        using var sp = services.BuildServiceProvider();

        using var worker = new TelemetryIngestionWorker(
            Options.Create(new TelemetryIngestionOptions
            {
                Enabled = true,
                ChannelCapacity = 256,
                MaxBatchSize = 16,
                BatchFlushWindowMs = 5,
                EvaluateMadThresholdOnIngest = true
            }),
            fakeMqtt,
            batchWriter,
            sp.GetRequiredService<IServiceScopeFactory>(),
            valveSignal,
            NullLogger<TelemetryIngestionWorker>.Instance);

        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        await worker.StartAsync(cts.Token);

        try
        {
            for (int i = 0; i < 25; i++)
            {
                var envelope = BuildTelemetryEnvelope(parcelId, 21.0m - (i * 0.05m), i);
                await fakeMqtt.DispatchTelemetryAsync(envelope, cts.Token);
            }

            var deadline = DateTime.UtcNow.AddSeconds(5);
            while (DateTime.UtcNow < deadline && worker.GetStatus().TotalRowsPersisted < 25)
            {
                await Task.Delay(15, cts.Token);
            }

            var status = worker.GetStatus();
            Assert.Equal(25, status.TotalMessagesReceived);
            Assert.Equal(25, status.TotalRowsPersisted);
            Assert.Equal(0, status.TotalBatchErrors);
            Assert.True(status.TotalBatchesFlushed >= 2);
            // Persistence latency must stay well below 50 ms despite 150 ms MAD evaluation delay
            Assert.True(status.AveragePersistenceLatencyMs < 50.0,
                $"Expected < 50 ms persistence latency, measured {status.AveragePersistenceLatencyMs:F2} ms.");

            // Valve wakeup signal fires once decoupled MAD evaluator completes
            bool signaled = await valveSignal.WaitAsync(TimeSpan.FromSeconds(3), cts.Token);
            Assert.True(signaled);
            Assert.True(worker.GetStatus().AutomatedEventsTriggered >= 1);
        }
        finally
        {
            await worker.StopAsync(CancellationToken.None);
        }
    }

    [Fact]
    public async Task TelemetryIngestionWorker_DrainsBufferedPacketsCleanlyOnGracefulShutdown()
    {
        var parcelId = Guid.NewGuid();
        var fakeMqtt = new FakeMqttClientService();
        var batchWriter = new InMemoryTelemetryBatchWriter();
        using var valveSignal = new ValveActuationSignal();

        var services = new ServiceCollection();
        services.AddScoped<IIrrigationSchedulingEngine>(_ => new TriggeringSchedulingEngine(triggerEvent: false));
        using var sp = services.BuildServiceProvider();

        // Long 500 ms coalescing window so StopAsync cancels right inside the coalescing wait with packets sitting in batchBuffer!
        using var worker = new TelemetryIngestionWorker(
            Options.Create(new TelemetryIngestionOptions
            {
                Enabled = true,
                MaxBatchSize = 64,
                BatchFlushWindowMs = 500,
                EvaluateMadThresholdOnIngest = false
            }),
            fakeMqtt,
            batchWriter,
            sp.GetRequiredService<IServiceScopeFactory>(),
            valveSignal,
            NullLogger<TelemetryIngestionWorker>.Instance);

        await worker.StartAsync(CancellationToken.None);

        for (int i = 0; i < 5; i++)
        {
            await fakeMqtt.DispatchTelemetryAsync(BuildTelemetryEnvelope(parcelId, 25.0m, i), CancellationToken.None);
        }

        // Brief pause so ExecuteAsync reads all 5 items into batchBuffer and enters the 500 ms coalescing wait
        await Task.Delay(30);

        // Stopping mid-coalescing-window must flush batchBuffer without losing any of the 5 packets
        await worker.StopAsync(CancellationToken.None);

        var status = worker.GetStatus();
        Assert.Equal(5, status.TotalMessagesReceived);
        Assert.Equal(5, status.TotalRowsPersisted);
        Assert.Equal(0, status.TotalBatchErrors);
    }

    [Fact]
    public async Task TelemetryIngestionWorker_IsolatesBatchWriterErrorsAndContinuesProcessing()
    {
        var parcelId = Guid.NewGuid();
        var fakeMqtt = new FakeMqttClientService();
        var writer = new InMemoryTelemetryBatchWriter(failFirstBatch: true);
        using var valveSignal = new ValveActuationSignal();

        var services = new ServiceCollection();
        services.AddScoped<IIrrigationSchedulingEngine>(_ => new TriggeringSchedulingEngine(triggerEvent: false));
        using var sp = services.BuildServiceProvider();

        using var worker = new TelemetryIngestionWorker(
            Options.Create(new TelemetryIngestionOptions
            {
                Enabled = true,
                MaxBatchSize = 1,
                BatchFlushWindowMs = 1,
                EvaluateMadThresholdOnIngest = false
            }),
            fakeMqtt,
            writer,
            sp.GetRequiredService<IServiceScopeFactory>(),
            valveSignal,
            NullLogger<TelemetryIngestionWorker>.Instance);

        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        await worker.StartAsync(cts.Token);

        try
        {
            var env = BuildTelemetryEnvelope(parcelId, 24.0m, 0);
            await fakeMqtt.DispatchTelemetryAsync(env, cts.Token);
            await Task.Delay(50, cts.Token);
            await fakeMqtt.DispatchTelemetryAsync(env, cts.Token);

            var deadline = DateTime.UtcNow.AddSeconds(3);
            while (DateTime.UtcNow < deadline && worker.GetStatus().TotalRowsPersisted < 1)
            {
                await Task.Delay(15, cts.Token);
            }

            var status = worker.GetStatus();
            Assert.Equal(1, status.TotalBatchErrors);
            Assert.Equal(1, status.TotalRowsPersisted);
        }
        finally
        {
            await worker.StopAsync(CancellationToken.None);
        }
    }

    // ─────────────────────────────────────────────────────────────────────────
    // 2. ValveActuatorWorker Signal Wakeup & Transient Error Isolation
    // ─────────────────────────────────────────────────────────────────────────

    [Fact]
    public async Task ValveActuatorWorker_WakesImmediatelyOnSignalAndIsolatesTransientErrors()
    {
        var countingActuator = new CountingValveActuatorService(failFirstCycle: true);
        using var signal = new ValveActuationSignal();

        var services = new ServiceCollection();
        services.AddScoped<IValveActuatorService>(_ => countingActuator);
        using var sp = services.BuildServiceProvider();

        using var worker = new ValveActuatorWorker(
            Options.Create(new TelemetryIngestionOptions
            {
                ValveActuatorEnabled = true,
                ValvePollIntervalMs = 30_000 // Long poll interval proves wakeup is driven by signal, not polling
            }),
            sp.GetRequiredService<IServiceScopeFactory>(),
            signal,
            NullLogger<ValveActuatorWorker>.Instance);

        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        await worker.StartAsync(cts.Token);

        try
        {
            // Wait for initial cycle (fails transiently)
            var waitFirst = DateTime.UtcNow.AddSeconds(3);
            while (DateTime.UtcNow < waitFirst && countingActuator.CycleCount < 1)
            {
                await Task.Delay(25, cts.Token);
            }
            Assert.Equal(1, countingActuator.CycleCount);

            // Signal immediate wakeup -> second cycle must execute promptly without waiting 30s
            signal.NotifyPendingWork();
            var waitSecond = DateTime.UtcNow.AddSeconds(3);
            while (DateTime.UtcNow < waitSecond && countingActuator.CycleCount < 2)
            {
                await Task.Delay(25, cts.Token);
            }
            Assert.True(countingActuator.CycleCount >= 2);
        }
        finally
        {
            await worker.StopAsync(CancellationToken.None);
        }
    }

    // ─────────────────────────────────────────────────────────────────────────
    // 3. AC2: Virtual Soil Response Loop (Active Valve Progressively Increases Moisture)
    // ─────────────────────────────────────────────────────────────────────────

    [Fact]
    public async Task SimulatorWorker_ActiveValveCommandVisiblyIncreasesSoilMoistureOnSubsequentTicks()
    {
        var parcelId = Guid.NewGuid();
        var eventId = Guid.NewGuid();
        var parcel = new SimulatedParcelContext(
            ParcelId: parcelId,
            ParcelName: "Valve-Response-Parcel",
            NodeId: $"sim-node-{parcelId.ToString("N")[..8]}-01",
            CropName: "Tomato",
            PlantingDate: new DateOnly(2026, 4, 20),
            CropMaxRootDepthM: 0.70m,
            FallbackKc: 1.15m,
            FieldCapacityPct: 32.0m,
            WiltingPointPct: 12.0m,
            SaturationPct: 45.0m,
            HydraulicConductivityMmPerHour: 15.0m,
            DailyEt0Mm: 5.0m,
            DailyEffectiveRainMm: 0m,
            TempMinC: 14.0m,
            TempMaxC: 28.0m,
            MeanAmbientHumidityPct: 55.0m,
            LastObservedMoisturePct: 20.0m,
            AreaHectares: 1.0m,
            IrrigationEfficiency: 0.88m);

        var source = new StaticSimulatorParcelSource(parcel);
        var publisher = new LoopbackSimulatorPublisher();
        var configPath = Path.Combine(AppContext.BaseDirectory, "Configuration", "crop_growth_stages.json");
        var phenology = new CropPhenologyService(
            Options.Create(new CropPhenologyOptions { ConfigFilePath = configPath }),
            NullLogger<CropPhenologyService>.Instance);

        using var worker = new SoilTelemetrySimulatorWorker(
            Options.Create(new SoilSimulatorOptions
            {
                Enabled = true,
                SimulatedTickMinutes = 30
            }),
            new SoilPhysicsEngine(),
            phenology,
            source,
            publisher,
            NullLogger<SoilTelemetrySimulatorWorker>.Instance,
            initialSimulatedClockUtc: new DateTimeOffset(2026, 7, 15, 11, 0, 0, TimeSpan.Zero));

        // Tick 0 (before valve opens): daylight drying drops moisture below 20.0%
        await worker.ExecuteTickAsync();
        decimal moistureBeforeValve = publisher.Packets[^1].SoilMoisturePct;
        Assert.True(moistureBeforeValve <= 20.0m);
        Assert.Equal(0, worker.GetStatus().ActiveValveCount);

        // Invalid/negative duration must be rejected (not silently defaulted)
        Assert.False(worker.StartValveActuation(parcelId, eventId, -60, 1000m));
        Assert.False(worker.StartValveActuation(parcelId, eventId, 600, -10m));
        Assert.Equal(0, worker.GetStatus().ActiveValveCount);

        // Dispatch valid VALVE_TRIGGER_OPEN (60 min = 2 ticks, 600,000 L gross on 1 ha)
        await worker.HandleValveCommandAsync(new ValveActuationCommand
        {
            EventId = eventId,
            ParcelId = parcelId,
            Action = ValveActionConstants.TriggerOpen,
            DurationSeconds = 3600,
            TargetVolumeLiters = 600_000m,
            Reason = IrrigationEventConstants.ReasonMadExceededDeficitRecovery
        }, CancellationToken.None);

        Assert.Equal(1, worker.GetStatus().ActiveValveCount);
        Assert.True(worker.GetStatus().Parcels.Single().IsValveActive);

        // Tick 1: AC2 — active watering visibly increases moisture immediately
        await worker.ExecuteTickAsync();
        decimal moistureTick1 = publisher.Packets[^1].SoilMoisturePct;
        Assert.True(moistureTick1 > moistureBeforeValve + 2.0m,
            $"Expected visible moisture increase on subsequent tick: {moistureBeforeValve}% -> {moistureTick1}%.");
        Assert.True(moistureTick1 <= 32.0m);

        // Tick 2: progressive rebound continues toward Field Capacity
        await worker.ExecuteTickAsync();
        decimal moistureTick2 = publisher.Packets[^1].SoilMoisturePct;
        Assert.True(moistureTick2 > moistureTick1,
            $"Expected progressive rebound on tick 2: {moistureTick1}% -> {moistureTick2}%.");
        Assert.True(moistureTick2 <= 32.0m);
        Assert.Equal(0, worker.GetStatus().ActiveValveCount);

        // Explicit VALVE_TRIGGER_CLOSE cancels an active valve immediately
        await worker.HandleValveCommandAsync(new ValveActuationCommand
        {
            EventId = Guid.NewGuid(),
            ParcelId = parcelId,
            Action = ValveActionConstants.TriggerOpen,
            DurationSeconds = 3600,
            TargetVolumeLiters = 200_000m,
            Reason = "MANUAL_TEST"
        }, CancellationToken.None);
        Assert.Equal(1, worker.GetStatus().ActiveValveCount);

        await worker.HandleValveCommandAsync(new ValveActuationCommand
        {
            EventId = Guid.Empty,
            ParcelId = parcelId,
            Action = ValveActionConstants.TriggerClose,
            DurationSeconds = 0,
            TargetVolumeLiters = 0m,
            Reason = "OPERATOR_ABORTED"
        }, CancellationToken.None);
        Assert.Equal(0, worker.GetStatus().ActiveValveCount);
    }

    // ─────────────────────────────────────────────────────────────────────────
    // 4. MosquittoTelemetryPublisher Valve Validation & Subscribe-Rejection Guard
    // ─────────────────────────────────────────────────────────────────────────

    [Fact]
    public async Task MosquittoTelemetryPublisher_EnforcesSubscribeGrantAndStrictValvePayloadBounds()
    {
        var rejectingClient = new RejectingSubscribeMqttClient();
        using var rejectingPublisher = new MosquittoTelemetryPublisher(
            Options.Create(new SoilSimulatorOptions { ReconnectInitialDelaySeconds = 1, ReconnectMaxDelaySeconds = 2 }),
            NullLogger<MosquittoTelemetryPublisher>.Instance,
            rejectingClient);

        // When broker rejects agri/actuator/+/valve subscription (NotAuthorized), EnsureConnectedAsync must disconnect & return false
        Assert.False(await rejectingPublisher.EnsureConnectedAsync());
        Assert.False(rejectingPublisher.IsConnected);
        Assert.True(rejectingClient.DisconnectedAfterRejection);

        using var publisher = new MosquittoTelemetryPublisher(
            Options.Create(new SoilSimulatorOptions()),
            NullLogger<MosquittoTelemetryPublisher>.Instance);

        var parcelId = Guid.NewGuid();
        var received = new List<ValveActuationCommand>();
        using var reg = publisher.RegisterValveCommandHandler((cmd, _) =>
        {
            received.Add(cmd);
            return Task.CompletedTask;
        });

        var validCmd = new ValveActuationCommand
        {
            EventId = Guid.NewGuid(),
            ParcelId = parcelId,
            Action = ValveActionConstants.TriggerOpen,
            DurationSeconds = 1800,
            TargetVolumeLiters = 14200m,
            Reason = "TEST"
        };

        await publisher.HandleValveMessageReceivedAsync(BuildReceivedArgs(
            MqttTopics.ValveActuatorForParcel(parcelId),
            MqttMessageSerializer.Serialize(validCmd)));
        Assert.Single(received);

        // Reject spoofed parcel_id, negative duration, empty event_id on OPEN, negative volume, invalid action, malformed JSON
        await publisher.HandleValveMessageReceivedAsync(BuildReceivedArgs(
            MqttTopics.ValveActuatorForParcel(parcelId),
            MqttMessageSerializer.Serialize(new ValveActuationCommand { EventId = Guid.NewGuid(), ParcelId = Guid.NewGuid(), Action = ValveActionConstants.TriggerOpen, DurationSeconds = 1800 })));
        await publisher.HandleValveMessageReceivedAsync(BuildReceivedArgs(
            MqttTopics.ValveActuatorForParcel(parcelId),
            MqttMessageSerializer.Serialize(new ValveActuationCommand { EventId = Guid.NewGuid(), ParcelId = parcelId, Action = ValveActionConstants.TriggerOpen, DurationSeconds = -10 })));
        await publisher.HandleValveMessageReceivedAsync(BuildReceivedArgs(
            MqttTopics.ValveActuatorForParcel(parcelId),
            MqttMessageSerializer.Serialize(new ValveActuationCommand { EventId = Guid.Empty, ParcelId = parcelId, Action = ValveActionConstants.TriggerOpen, DurationSeconds = 1800 })));
        await publisher.HandleValveMessageReceivedAsync(BuildReceivedArgs(
            MqttTopics.ValveActuatorForParcel(parcelId),
            MqttMessageSerializer.Serialize(new ValveActuationCommand { EventId = Guid.NewGuid(), ParcelId = parcelId, Action = ValveActionConstants.TriggerOpen, DurationSeconds = 1800, TargetVolumeLiters = -5m })));
        await publisher.HandleValveMessageReceivedAsync(BuildReceivedArgs(
            MqttTopics.ValveActuatorForParcel(parcelId),
            $"{{\"event_id\":\"{Guid.NewGuid()}\",\"parcel_id\":\"{parcelId}\",\"action\":\"INVALID_ACTION\"}}"));
        await publisher.HandleValveMessageReceivedAsync(BuildReceivedArgs(MqttTopics.ValveActuatorForParcel(parcelId), "{bad"));
        await publisher.HandleValveMessageReceivedAsync(BuildReceivedArgs(MqttTopics.TelemetryForParcel(parcelId), MqttMessageSerializer.Serialize(validCmd)));

        Assert.Single(received);
    }

    // ─────────────────────────────────────────────────────────────────────────
    // 5. EfCoreTelemetryBatchWriter Helpers & Contract Enum Serialization
    // ─────────────────────────────────────────────────────────────────────────

    [Fact]
    public void BatchWriterHelpersAndContractEnums_MatchDatabaseAndFrontendSpecifications()
    {
        Assert.Equal(0.0m, EfCoreTelemetryBatchWriter.ConvertBatteryVoltageToPercent(3.20m));
        Assert.Equal(50.0m, EfCoreTelemetryBatchWriter.ConvertBatteryVoltageToPercent(3.70m));
        Assert.Equal(100.0m, EfCoreTelemetryBatchWriter.ConvertBatteryVoltageToPercent(4.20m));
        Assert.Equal(100.0m, EfCoreTelemetryBatchWriter.ConvertBatteryVoltageToPercent(4.50m));
        Assert.Equal(0.0m, EfCoreTelemetryBatchWriter.ConvertBatteryVoltageToPercent(2.80m));

        Assert.Equal("node-1", EfCoreTelemetryBatchWriter.NormalizeHardwareUid("  node-1  "));
        Assert.Equal(64, EfCoreTelemetryBatchWriter.NormalizeHardwareUid(new string('x', 80)).Length);

        var statusDto = new IrrigationStatusDto
        {
            ValveState = ValveState.Stopping,
            FlowRateLpm = 100.0m,
            ActiveEvent = new IrrigationEventDto
            {
                Id = Guid.NewGuid(),
                TriggerType = IrrigationTriggerType.ManualOverride,
                Status = IrrigationEventStatus.InProgress,
                ScheduledStart = DateTime.UtcNow,
                ActualStart = DateTime.UtcNow,
                DurationMinutes = 30,
                WaterVolumeLiters = 3000m
            },
            ServerTime = DateTime.UtcNow
        };

        var json = JsonSerializer.Serialize(statusDto, new JsonSerializerOptions(JsonSerializerDefaults.Web));
        Assert.Contains("\"valveState\":\"STOPPING\"", json);
        Assert.Contains("\"triggerType\":\"MANUAL_OVERRIDE\"", json);
        Assert.Contains("\"status\":\"IN_PROGRESS\"", json);
    }

    // ─────────────────────────────────────────────────────────────────────────
    // 6. ValveActuatorController Contract Status Codes & Production Redaction
    // ─────────────────────────────────────────────────────────────────────────

    [Fact]
    public async Task ValveActuatorController_ReturnsExactContractStatusCodesAndRedactsInProduction()
    {
        var parcelId = Guid.NewGuid();
        var eventId = Guid.NewGuid();
        var fakeValveService = new FakeValveActuatorService(parcelId, eventId);
        var fakeIngestion = new FakeTelemetryIngestionService();
        var devController = new ValveActuatorController(fakeValveService, fakeIngestion, new FakeHostEnvironment(Environments.Development));

        // §2 Telemetry
        Assert.IsType<OkObjectResult>((await devController.GetParcelTelemetry(parcelId, "7d")).Result);
        var badWin = Assert.IsType<ObjectResult>((await devController.GetParcelTelemetry(parcelId, "99d")).Result);
        Assert.Equal(400, badWin.StatusCode);
        var notFoundTel = Assert.IsType<ObjectResult>((await devController.GetParcelTelemetry(Guid.NewGuid(), "7d")).Result);
        Assert.Equal(404, notFoundTel.StatusCode);

        // §3 Irrigation Status
        var statusOk = Assert.IsType<OkObjectResult>((await devController.GetParcelIrrigationStatus(parcelId)).Result);
        Assert.Equal(ValveState.Closed, Assert.IsType<IrrigationStatusDto>(statusOk.Value).ValveState);
        var statusNotFound = Assert.IsType<ObjectResult>((await devController.GetParcelIrrigationStatus(Guid.NewGuid())).Result);
        Assert.Equal(404, statusNotFound.StatusCode);

        // §4 Manual Override
        var accepted = Assert.IsType<AcceptedResult>((await devController.StartManualIrrigation(parcelId, new ManualIrrigationRequestDto { DurationMinutes = 30 })).Result);
        Assert.Equal(202, accepted.StatusCode);
        var badDur = Assert.IsType<ObjectResult>((await devController.StartManualIrrigation(parcelId, new ManualIrrigationRequestDto { DurationMinutes = 20 })).Result);
        Assert.Equal(400, badDur.StatusCode);
        var conflict = Assert.IsType<ObjectResult>((await devController.StartManualIrrigation(parcelId, new ManualIrrigationRequestDto { DurationMinutes = 45 })).Result);
        Assert.Equal(409, conflict.StatusCode);

        // §5 Abort: 503 when broker unavailable -> 200 OK once broker recovers -> 409 when already finished
        fakeValveService.BrokerUnavailableOnAbort = true;
        var unavailable = Assert.IsType<ObjectResult>((await devController.AbortIrrigation(parcelId, eventId)).Result);
        Assert.Equal(503, unavailable.StatusCode);

        fakeValveService.BrokerUnavailableOnAbort = false;
        var abortOk = Assert.IsType<OkObjectResult>((await devController.AbortIrrigation(parcelId, eventId)).Result);
        Assert.Equal(IrrigationEventStatus.Aborted, Assert.IsType<IrrigationEventDto>(abortOk.Value).Status);
        var abortConflict = Assert.IsType<ObjectResult>((await devController.AbortIrrigation(parcelId, eventId)).Result);
        Assert.Equal(409, abortConflict.StatusCode);

        // Ingestion diagnostics: full metrics in Development, redacted in Production
        var devMetrics = Assert.IsType<TelemetryIngestionStatusDto>(Assert.IsType<OkObjectResult>(devController.GetIngestionStatus().Result).Value);
        Assert.Equal(10, devMetrics.TotalRowsPersisted);

        var prodController = new ValveActuatorController(fakeValveService, fakeIngestion, new FakeHostEnvironment(Environments.Production));
        var prodMetrics = Assert.IsType<TelemetryIngestionStatusDto>(Assert.IsType<OkObjectResult>(prodController.GetIngestionStatus().Result).Value);
        Assert.True(prodMetrics.IsRunning);
        Assert.Equal(0, prodMetrics.TotalRowsPersisted);
        Assert.Equal(0.0, prodMetrics.LastPersistenceLatencyMs);
    }

    // ─────────────────────────────────────────────────────────────────────────
    // Test Helpers & Fakes
    // ─────────────────────────────────────────────────────────────────────────

    private static TelemetryMessageEnvelope BuildTelemetryEnvelope(Guid parcelId, decimal moisturePct, int offsetSeconds) =>
        new(
            Topic: MqttTopics.TelemetryForParcel(parcelId),
            ParcelId: parcelId,
            Payload: new SensorTelemetryMessage
            {
                NodeId = "sim-node-ingest-01",
                ParcelId = parcelId,
                Timestamp = DateTimeOffset.UtcNow.AddSeconds(offsetSeconds),
                SoilMoisturePct = moisturePct,
                SoilTemperatureC = 22.5m,
                AmbientHumidityPct = 50.0m,
                BatteryVoltage = 4.05m
            },
            ReceivedAtUtc: DateTime.UtcNow);

    private static MqttApplicationMessageReceivedEventArgs BuildReceivedArgs(string topic, string payload)
    {
        var msg = new MqttApplicationMessage
        {
            Topic = topic,
            Payload = new ReadOnlySequence<byte>(Encoding.UTF8.GetBytes(payload))
        };
        return new MqttApplicationMessageReceivedEventArgs("sim-test", msg, new MQTTnet.Packets.MqttPublishPacket(), null);
    }

    private sealed class FakeHostEnvironment(string environmentName) : IHostEnvironment
    {
        public string EnvironmentName { get; set; } = environmentName;
        public string ApplicationName { get; set; } = "AgriTech.Api.Tests";
        public string ContentRootPath { get; set; } = string.Empty;
        public IFileProvider ContentRootFileProvider { get; set; } = new NullFileProvider();
    }

    private sealed class FakeMqttClientService : IMqttClientService
    {
        private readonly ConcurrentDictionary<Guid, Func<TelemetryMessageEnvelope, CancellationToken, Task>> _handlers = new();
        public bool IsConnected => true;
        public MqttConnectionStatusDto GetStatus() => new() { Enabled = true, IsConnected = true };
        public Task PublishValveCommandAsync(ValveActuationCommand command, CancellationToken cancellationToken = default) => Task.CompletedTask;
        public Task PublishRawAsync(string topic, string payload, MqttQualityOfServiceLevel qos = MqttQualityOfServiceLevel.AtLeastOnce, bool retain = false, string contentType = "application/json", CancellationToken cancellationToken = default) => Task.CompletedTask;

        public IDisposable RegisterTelemetryHandler(Func<TelemetryMessageEnvelope, CancellationToken, Task> handler)
        {
            var id = Guid.NewGuid();
            _handlers[id] = handler;
            return new Reg(_handlers, id);
        }

        public async Task DispatchTelemetryAsync(TelemetryMessageEnvelope envelope, CancellationToken ct)
        {
            foreach (var h in _handlers.Values)
            {
                await h(envelope, ct);
            }
        }

        private sealed class Reg(ConcurrentDictionary<Guid, Func<TelemetryMessageEnvelope, CancellationToken, Task>> dict, Guid id) : IDisposable
        {
            public void Dispose() => dict.TryRemove(id, out _);
        }
    }

    private sealed class InMemoryTelemetryBatchWriter(bool failFirstBatch = false) : ITelemetryBatchWriter
    {
        private int _calls;

        public Task<TelemetryBatchWriteResult> PersistBatchAsync(
            IReadOnlyList<TelemetryMessageEnvelope> batch,
            CancellationToken cancellationToken = default)
        {
            int attempt = Interlocked.Increment(ref _calls);
            if (failFirstBatch && attempt == 1)
            {
                throw new InvalidOperationException("Simulated transient DB write failure");
            }

            var latest = batch
                .GroupBy(e => e.ParcelId)
                .Select(g =>
                {
                    var last = g.OrderByDescending(x => x.Payload.Timestamp).First();
                    return new PersistedParcelTelemetrySample(g.Key, last.Payload.SoilMoisturePct, last.Payload.Timestamp.UtcDateTime);
                })
                .ToArray();

            return Task.FromResult(new TelemetryBatchWriteResult(batch.Count, 0, latest));
        }
    }

    private sealed class TriggeringSchedulingEngine(bool triggerEvent, int simulatedDelayMs = 0) : IIrrigationSchedulingEngine
    {
        public async Task<ParcelIrrigationEvaluationResponseDto?> EvaluateAndScheduleParcelAsync(
            Guid parcelId,
            ParcelIrrigationEvaluationRequestDto? request = null,
            CancellationToken cancellationToken = default)
        {
            if (simulatedDelayMs > 0)
            {
                await Task.Delay(simulatedDelayMs, cancellationToken);
            }

            return new ParcelIrrigationEvaluationResponseDto
            {
                ParcelId = parcelId,
                ParcelName = "Test",
                CropType = "Tomato",
                EventCreated = triggerEvent,
                ScheduledEvent = triggerEvent ? new IrrigationEventDto { Id = Guid.NewGuid(), Status = IrrigationEventStatus.Pending } : null
            };
        }

        public SoilHydraulicCapacityDto CalculateHydraulicCapacity(SoilProfile soilProfile, decimal effectiveRootDepthM, decimal? madFractionOverride = null) => throw new NotImplementedException();
        public DailyWaterBalanceResultDto ComputeDailyWaterBalance(SoilProfile soilProfile, decimal previousDepletionMm, decimal etcMm, decimal precipitationMm, decimal irrigationMm, decimal effectiveRootDepthM, decimal areaHectares, decimal irrigationEfficiency, decimal systemFlowRateLpm, decimal? madFractionOverride = null) => throw new NotImplementedException();
        public IrrigationRefillPlanDto CalculateRefillPlan(decimal deficitDepthMm, decimal areaHectares, decimal irrigationEfficiency, decimal systemFlowRateLpm, decimal fieldCapacityFraction, decimal effectiveRootDepthM) => throw new NotImplementedException();
        public decimal ComputeDepletionFromMoisturePct(SoilProfile soilProfile, decimal soilMoisturePct, decimal effectiveRootDepthM) => throw new NotImplementedException();
        public decimal? EstimateHoursUntilTrigger(decimal currentDepletionMm, decimal rawMm, decimal dailyEtcMm, decimal dailyEffectivePrecipMm) => throw new NotImplementedException();
        public Task<SoilProfile?> GetSoilProfileAsync(string soilProfileId, CancellationToken cancellationToken = default) => throw new NotImplementedException();
        public Task<WaterBudgetDto?> GetParcelWaterBudgetAsync(Guid parcelId, DateOnly? targetDate = null, CancellationToken cancellationToken = default) => throw new NotImplementedException();
        public Task<IReadOnlyList<IrrigationEventDto>?> GetParcelIrrigationEventsAsync(Guid parcelId, int limit = 50, CancellationToken cancellationToken = default) => throw new NotImplementedException();
    }

    private sealed class CountingValveActuatorService(bool failFirstCycle) : IValveActuatorService
    {
        private int _cycleCount;
        public int CycleCount => Volatile.Read(ref _cycleCount);

        public Task<ValveCycleSummaryDto> ProcessLifecycleCycleAsync(DateTime? utcNow = null, CancellationToken cancellationToken = default)
        {
            int n = Interlocked.Increment(ref _cycleCount);
            if (failFirstCycle && n == 1)
            {
                throw new InvalidOperationException("Simulated transient valve cycle failure");
            }

            return Task.FromResult(new ValveCycleSummaryDto(0, 0, 0));
        }

        public Task<IrrigationStatusDto?> GetParcelIrrigationStatusAsync(Guid parcelId, CancellationToken cancellationToken = default) => throw new NotImplementedException();
        public Task<ValveOperationResult> StartManualIrrigationAsync(Guid parcelId, int durationMinutes, Guid? triggeredByUserId = null, CancellationToken cancellationToken = default) => throw new NotImplementedException();
        public Task<ValveOperationResult> AbortIrrigationEventAsync(Guid parcelId, Guid eventId, CancellationToken cancellationToken = default) => throw new NotImplementedException();
        public Task<ParcelTelemetrySeriesDto?> GetParcelTelemetrySeriesAsync(Guid parcelId, string window, CancellationToken cancellationToken = default) => throw new NotImplementedException();
    }

    private sealed class StaticSimulatorParcelSource(SimulatedParcelContext ctx) : ISimulatorParcelSource
    {
        public Task<IReadOnlyList<SimulatedParcelContext>> LoadActiveParcelsAsync(DateOnly simulatedDate, IReadOnlySet<Guid>? alreadyInitializedParcelIds = null, CancellationToken cancellationToken = default)
            => Task.FromResult<IReadOnlyList<SimulatedParcelContext>>(new[] { ctx });
    }

    private sealed class LoopbackSimulatorPublisher : ISimulatorMqttPublisher
    {
        public List<SensorTelemetryMessage> Packets { get; } = new();
        public bool IsConnected => true;
        public long PublishedPacketCount => Packets.Count;
        public Task<bool> EnsureConnectedAsync(CancellationToken cancellationToken = default) => Task.FromResult(true);
        public Task<bool> PublishTelemetryAsync(SensorTelemetryMessage telemetry, CancellationToken cancellationToken = default)
        {
            Packets.Add(telemetry);
            return Task.FromResult(true);
        }
        public IDisposable RegisterValveCommandHandler(Func<ValveActuationCommand, CancellationToken, Task> handler) => new DummyDisp();
        public Task DisconnectAsync(CancellationToken cancellationToken = default) => Task.CompletedTask;
        public void Dispose() { }
        private sealed class DummyDisp : IDisposable { public void Dispose() { } }
    }

    private sealed class RejectingSubscribeMqttClient : IMqttClient
    {
        private volatile bool _isConnected;
        public bool DisconnectedAfterRejection { get; private set; }
        public bool IsConnected => _isConnected;
        public MqttClientOptions? Options { get; private set; }
        public event Func<MqttApplicationMessageReceivedEventArgs, Task>? ApplicationMessageReceivedAsync;
        public event Func<MqttClientConnectedEventArgs, Task>? ConnectedAsync;
        public event Func<MqttClientConnectingEventArgs, Task>? ConnectingAsync;
        public event Func<MqttClientDisconnectedEventArgs, Task>? DisconnectedAsync;
        public event Func<InspectMqttPacketEventArgs, Task>? InspectPacketAsync;

        public Task<MqttClientConnectResult> ConnectAsync(MqttClientOptions options, CancellationToken cancellationToken = default)
        {
            Options = options;
            _isConnected = true;
            return Task.FromResult(new MqttClientConnectResult());
        }

        public Task<MqttClientSubscribeResult> SubscribeAsync(MqttClientSubscribeOptions options, CancellationToken cancellationToken = default)
        {
            var items = options.TopicFilters
                .Select(f => new MqttClientSubscribeResultItem(f, MqttClientSubscribeResultCode.NotAuthorized))
                .ToList();
            return Task.FromResult(new MqttClientSubscribeResult(1, items, "NotAuthorized", new List<MQTTnet.Packets.MqttUserProperty>()));
        }

        public Task DisconnectAsync(MqttClientDisconnectOptions options, CancellationToken cancellationToken = default)
        {
            _isConnected = false;
            DisconnectedAfterRejection = true;
            return Task.CompletedTask;
        }

        public Task<MqttClientPublishResult> PublishAsync(MqttApplicationMessage applicationMessage, CancellationToken cancellationToken = default) => throw new NotImplementedException();
        public Task<MqttClientUnsubscribeResult> UnsubscribeAsync(MqttClientUnsubscribeOptions options, CancellationToken cancellationToken = default) => throw new NotImplementedException();
        public Task PingAsync(CancellationToken cancellationToken = default) => Task.CompletedTask;
        public Task SendEnhancedAuthenticationExchangeDataAsync(MqttEnhancedAuthenticationExchangeData data, CancellationToken cancellationToken = default) => Task.CompletedTask;
        public void Dispose()
        {
            _ = ApplicationMessageReceivedAsync;
            _ = ConnectedAsync;
            _ = ConnectingAsync;
            _ = DisconnectedAsync;
            _ = InspectPacketAsync;
        }
    }

    private sealed class FakeValveActuatorService : IValveActuatorService
    {
        private readonly Guid _parcelId;
        private readonly Guid _eventId;
        private bool _hasActive;
        private bool _aborted;
        public bool BrokerUnavailableOnAbort { get; set; }

        public FakeValveActuatorService(Guid parcelId, Guid eventId)
        {
            _parcelId = parcelId;
            _eventId = eventId;
        }

        public Task<ValveCycleSummaryDto> ProcessLifecycleCycleAsync(DateTime? utcNow = null, CancellationToken cancellationToken = default)
            => Task.FromResult(new ValveCycleSummaryDto(0, 0, 0));

        public Task<IrrigationStatusDto?> GetParcelIrrigationStatusAsync(Guid parcelId, CancellationToken cancellationToken = default)
            => Task.FromResult(parcelId == _parcelId
                ? new IrrigationStatusDto { ValveState = ValveState.Closed, FlowRateLpm = 100m, ServerTime = DateTime.UtcNow }
                : null);

        public Task<ValveOperationResult> StartManualIrrigationAsync(Guid parcelId, int durationMinutes, Guid? triggeredByUserId = null, CancellationToken cancellationToken = default)
        {
            if (durationMinutes is not (15 or 30 or 45 or 60))
                return Task.FromResult(new ValveOperationResult(ValveCommandOutcome.BadRequest, ErrorDetail: "Invalid duration."));
            if (parcelId != _parcelId)
                return Task.FromResult(new ValveOperationResult(ValveCommandOutcome.NotFound, ErrorDetail: "Not found."));
            if (_hasActive)
                return Task.FromResult(new ValveOperationResult(ValveCommandOutcome.Conflict, ErrorDetail: "Already active."));

            _hasActive = true;
            return Task.FromResult(new ValveOperationResult(ValveCommandOutcome.Success, new IrrigationEventDto
            {
                Id = _eventId,
                TriggerType = IrrigationTriggerType.ManualOverride,
                Status = IrrigationEventStatus.InProgress,
                ScheduledStart = DateTime.UtcNow,
                ActualStart = DateTime.UtcNow,
                DurationMinutes = durationMinutes,
                WaterVolumeLiters = durationMinutes * 100m
            }));
        }

        public Task<ValveOperationResult> AbortIrrigationEventAsync(Guid parcelId, Guid eventId, CancellationToken cancellationToken = default)
        {
            if (parcelId != _parcelId || eventId != _eventId)
                return Task.FromResult(new ValveOperationResult(ValveCommandOutcome.NotFound, ErrorDetail: "Not found."));
            if (_aborted)
                return Task.FromResult(new ValveOperationResult(ValveCommandOutcome.Conflict, ErrorDetail: "Already finished."));
            if (BrokerUnavailableOnAbort)
                return Task.FromResult(new ValveOperationResult(ValveCommandOutcome.ServiceUnavailable, ErrorDetail: "Broker offline."));

            _aborted = true;
            _hasActive = false;
            return Task.FromResult(new ValveOperationResult(ValveCommandOutcome.Success, new IrrigationEventDto
            {
                Id = eventId,
                TriggerType = IrrigationTriggerType.ManualOverride,
                Status = IrrigationEventStatus.Aborted,
                ScheduledStart = DateTime.UtcNow,
                CompletedAt = DateTime.UtcNow,
                DurationMinutes = 30,
                WaterVolumeLiters = 3000m
            }));
        }

        public Task<ParcelTelemetrySeriesDto?> GetParcelTelemetrySeriesAsync(Guid parcelId, string window, CancellationToken cancellationToken = default)
        {
            if (parcelId != _parcelId)
                return Task.FromResult<ParcelTelemetrySeriesDto?>(null);
            return Task.FromResult<ParcelTelemetrySeriesDto?>(new ParcelTelemetrySeriesDto { ParcelId = parcelId, Window = window, Resolution = "day" });
        }
    }

    private sealed class FakeTelemetryIngestionService : ITelemetryIngestionService
    {
        public TelemetryIngestionStatusDto GetStatus() => new(true, true, 0, 10, 10, 0, 2, 0, 1, 8.2, 7.5, 11.1, DateTime.UtcNow);
        public ValueTask EnqueueAsync(TelemetryMessageEnvelope envelope, CancellationToken cancellationToken = default) => ValueTask.CompletedTask;
    }
}
