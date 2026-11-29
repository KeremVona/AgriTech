using System.Collections.Concurrent;
using AgriTech.Api.Configuration;
using AgriTech.Api.Messaging;
using AgriTech.Api.Services;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Xunit;

namespace AgriTech.Api.Tests;

/// <summary>
/// Live end-to-end integration test against Eclipse Mosquitto 2.0 Docker broker (agritech_mqtt on 127.0.0.1:1883).
/// Verifies BACK-305 + BACK-304 full pub/sub pipeline:
///   SoilTelemetrySimulatorWorker -> MosquittoTelemetryPublisher (agritech_simulator)
///     -> Docker Mosquitto (agri/telemetry/{parcelId})
///     -> MqttClientService (agritech_backend subscribed to agri/telemetry/#).
/// </summary>
[Trait("Category", "Integration")]
public class SoilSimulatorBrokerIntegrationTests
{
    private const string BrokerHost = "127.0.0.1";
    private const int BrokerPort = 1883;

    private static readonly string BackendPassword =
        Environment.GetEnvironmentVariable("MQTT_BACKEND_PASSWORD") ?? "agritech_backend_dev_pwd";
    private static readonly string SimulatorPassword =
        Environment.GetEnvironmentVariable("MQTT_SIMULATOR_PASSWORD") ?? "agritech_simulator_dev_pwd";

    [Fact]
    public async Task SimulatorWorker_Publishes24HourDiurnalCycleOverLiveMosquittoToBackendSubscriber()
    {
        var parcelId = Guid.NewGuid();
        var receivedPackets = new ConcurrentQueue<SensorTelemetryMessage>();
        var all24Received = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        // 1. Start backend MQTT subscriber (agritech_backend on agri/telemetry/#)
        using var backendMqtt = new MqttClientService(
            Options.Create(new MqttOptions
            {
                Enabled = true,
                Host = BrokerHost,
                Port = BrokerPort,
                ClientId = $"agritech-backend-sim-it-{Guid.NewGuid():N}",
                Username = "agritech_backend",
                Password = BackendPassword,
                CleanSession = true
            }),
            NullLogger<MqttClientService>.Instance);

        using var reg = backendMqtt.RegisterTelemetryHandler((envelope, _) =>
        {
            if (envelope.ParcelId == parcelId)
            {
                receivedPackets.Enqueue(envelope.Payload);
                if (receivedPackets.Count >= 24)
                {
                    all24Received.TrySetResult();
                }
            }
            return Task.CompletedTask;
        });

        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(25));
        await backendMqtt.StartAsync(cts.Token);

        try
        {
            // Wait until backend subscriber is connected and subscribed to agri/telemetry/#
            var deadline = DateTime.UtcNow.AddSeconds(10);
            while (DateTime.UtcNow < deadline && !backendMqtt.GetStatus().IsSubscribedToTelemetry)
            {
                await Task.Delay(100, cts.Token);
            }
            Assert.True(backendMqtt.GetStatus().IsSubscribedToTelemetry, "Backend MQTT client did not subscribe in time.");

            // 2. Wire simulator worker + real MosquittoTelemetryPublisher (agritech_simulator)
            var simOptions = Options.Create(new SoilSimulatorOptions
            {
                Enabled = true,
                SimulatedTickMinutes = 60,
                MqttHost = BrokerHost,
                MqttPort = BrokerPort,
                ClientId = $"agritech-sim-it-{Guid.NewGuid():N}",
                Username = "agritech_simulator",
                Password = SimulatorPassword,
                InitialAvailableWaterFraction = 0.90m,
                InitialBatteryVoltage = 4.15m,
                BatteryDischargeVoltsPerDay = 0.012m,
                BatteryTxDrawVoltsPerPacket = 0.0002m
            });

            using var publisher = new MosquittoTelemetryPublisher(simOptions, NullLogger<MosquittoTelemetryPublisher>.Instance);
            var configPath = Path.Combine(AppContext.BaseDirectory, "Configuration", "crop_growth_stages.json");
            var phenology = new CropPhenologyService(
                Options.Create(new CropPhenologyOptions { ConfigFilePath = configPath }),
                NullLogger<CropPhenologyService>.Instance);

            var parcelContext = new SimulatedParcelContext(
                ParcelId: parcelId,
                ParcelName: "Live-MQTT-Test-Parcel",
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
                LastObservedMoisturePct: null);

            using var worker = new SoilTelemetrySimulatorWorker(
                simOptions,
                new SoilPhysicsEngine(),
                phenology,
                new StaticParcelSource(parcelContext),
                publisher,
                NullLogger<SoilTelemetrySimulatorWorker>.Instance,
                initialSimulatedClockUtc: new DateTimeOffset(2026, 7, 15, 6, 0, 0, TimeSpan.Zero));

            // Execute 24 simulated hours over real Mosquitto broker
            for (int hour = 0; hour < 24; hour++)
            {
                var summary = await worker.ExecuteTickAsync(cts.Token);
                Assert.Equal(1, summary.PacketsPublished);
                Assert.Equal(0, summary.PublishFailures);
            }

            // Wait for all 24 packets to arrive at backend subscriber via agri/telemetry/#
            await all24Received.Task.WaitAsync(TimeSpan.FromSeconds(10), cts.Token);

            var ordered = receivedPackets.OrderBy(p => p.Timestamp).ToList();
            Assert.Equal(24, ordered.Count);

            // Verify diurnal physics across live broker round-trip
            var at18 = ordered.Single(p => p.Timestamp.Hour == 18);
            var at06Next = ordered.Last(); // 06:00 next day
            var at15 = ordered.Single(p => p.Timestamp.Hour == 15);
            var at03 = ordered.Single(p => p.Timestamp.Hour == 3);

            Assert.True(at18.SoilMoisturePct < 29.5m); // Continuous daytime decline from 30.0%
            Assert.Equal(at18.SoilMoisturePct, at06Next.SoilMoisturePct); // Exact nighttime stabilization
            Assert.Equal(28.00m, at15.SoilTemperatureC); // Afternoon peak
            Assert.Equal(14.00m, at03.SoilTemperatureC); // Pre-dawn trough
            Assert.True(ordered[^1].BatteryVoltage < ordered[0].BatteryVoltage);

            await publisher.DisconnectAsync(cts.Token);
        }
        finally
        {
            await backendMqtt.StopAsync(CancellationToken.None);
        }
    }

    private sealed class StaticParcelSource : ISimulatorParcelSource
    {
        private readonly IReadOnlyList<SimulatedParcelContext> _list;
        public StaticParcelSource(SimulatedParcelContext ctx) => _list = new[] { ctx };
        public Task<IReadOnlyList<SimulatedParcelContext>> LoadActiveParcelsAsync(
            DateOnly simulatedDate,
            IReadOnlySet<Guid>? alreadyInitializedParcelIds = null,
            CancellationToken cancellationToken = default)
            => Task.FromResult(_list);
    }
}
