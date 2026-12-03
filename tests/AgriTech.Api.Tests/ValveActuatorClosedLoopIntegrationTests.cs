using AgriTech.Api.Configuration;
using AgriTech.Api.Data;
using AgriTech.Api.Messaging;
using AgriTech.Api.Models;
using AgriTech.Api.Models.DTOs;
using AgriTech.Api.Services;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using NetTopologySuite.Geometries;
using Xunit;

namespace AgriTech.Api.Tests;

/// <summary>
/// Full live closed-loop integration test against Docker PostgreSQL (127.0.0.1:5432) and Eclipse Mosquitto (127.0.0.1:1883).
/// Validates BACK-306 acceptance criteria end-to-end:
///   1. Incoming MQTT messages on agri/telemetry/# persist to PostgreSQL sensor_telemetry with latency &lt; 50 ms.
///   2. ValveActuatorService dispatches VALVE_TRIGGER_OPEN over MQTT and transitions PENDING -&gt; IN_PROGRESS -&gt; COMPLETED.
///   3. Active watering commands received over MQTT visibly increase virtual soil moisture on the subsequent simulator tick.
/// </summary>
[Trait("Category", "Integration")]
public class ValveActuatorClosedLoopIntegrationTests
{
    private const string DefaultConnectionString =
        "Host=localhost;Port=5432;Database=agritech_db;Username=postgres;Password=postgres";

    private static readonly string BackendPassword =
        Environment.GetEnvironmentVariable("MQTT_BACKEND_PASSWORD") ?? "agritech_backend_dev_pwd";
    private static readonly string SimulatorPassword =
        Environment.GetEnvironmentVariable("MQTT_SIMULATOR_PASSWORD") ?? "agritech_simulator_dev_pwd";

    [Fact]
    public async Task ClosedLoop_MqttTelemetryPersistsUnder50msAndActiveValveReboundsSimulatorMoisture()
    {
        var connStr = Environment.GetEnvironmentVariable("DB_CONNECTION_STRING") ?? DefaultConnectionString;
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddDbContext<AgriTechDbContext>(opt =>
            opt.UseNpgsql(connStr, npgsql => npgsql.UseNetTopologySuite()));

        var configPath = Path.Combine(AppContext.BaseDirectory, "Configuration", "crop_growth_stages.json");
        services.AddSingleton<ICropPhenologyService>(_ => new CropPhenologyService(
            Options.Create(new CropPhenologyOptions { ConfigFilePath = configPath }),
            NullLogger<CropPhenologyService>.Instance));
        services.AddScoped<IIrrigationSchedulingEngine, IrrigationSchedulingEngine>();

        var ingestionOptions = Options.Create(new TelemetryIngestionOptions
        {
            Enabled = true,
            ValveActuatorEnabled = true,
            ChannelCapacity = 256,
            MaxBatchSize = 16,
            BatchFlushWindowMs = 5,
            EvaluateMadThresholdOnIngest = true, // Tests full autonomous Telemetry -> MAD -> PENDING -> Valve -> Rebound loop!
            ValveDurationAccelerationFactor = 1.0
        });
        services.AddSingleton(ingestionOptions);

        using var sp = services.BuildServiceProvider();
        var scopeFactory = sp.GetRequiredService<IServiceScopeFactory>();

        // 1. Seed temporary test field + dry Tomato/sandy_loam parcel in live PostgreSQL
        Guid fieldId = Guid.NewGuid();
        Guid parcelId = Guid.NewGuid();
        var gf = new GeometryFactory(new PrecisionModel(), 4326);

        using (var setupScope = scopeFactory.CreateScope())
        {
            var db = setupScope.ServiceProvider.GetRequiredService<AgriTechDbContext>();
            var ownerId = await db.Users.Select(u => u.Id).FirstAsync();
            var tomatoId = await db.Crops.Where(c => c.CommonName == "Tomato").Select(c => c.Id).FirstAsync();

            var fieldPoly = gf.CreatePolygon(new[]
            {
                new Coordinate(31.10, 39.10), new Coordinate(31.12, 39.10),
                new Coordinate(31.12, 39.12), new Coordinate(31.10, 39.12),
                new Coordinate(31.10, 39.10)
            });
            var parcelPoly = gf.CreatePolygon(new[]
            {
                new Coordinate(31.102, 39.102), new Coordinate(31.110, 39.102),
                new Coordinate(31.110, 39.110), new Coordinate(31.102, 39.110),
                new Coordinate(31.102, 39.102)
            });

            db.Fields.Add(new Field
            {
                Id = fieldId,
                OwnerId = ownerId,
                Name = $"Back306-ClosedLoop-{fieldId:N}"[..36],
                BoundaryGeom = fieldPoly
            });
            db.Parcels.Add(new Parcel
            {
                Id = parcelId,
                FieldId = fieldId,
                CropId = tomatoId,
                SoilProfileId = "sandy_loam",
                Name = "Back306-Test-Parcel",
                BoundaryGeom = parcelPoly,
                AreaHectares = 1.00m,
                PlantingDate = new DateOnly(2026, 4, 20),
                SystemFlowRateLpm = 200.00m,
                IrrigationEfficiency = 0.88m
            });
            await db.SaveChangesAsync();
        }

        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        using var backendMqtt = new MqttClientService(
            Options.Create(new MqttOptions
            {
                Enabled = true,
                Host = "127.0.0.1",
                Port = 1883,
                ClientId = $"agritech-backend-306-it-{Guid.NewGuid():N}",
                Username = "agritech_backend",
                Password = BackendPassword,
                CleanSession = true
            }),
            NullLogger<MqttClientService>.Instance);

        using var valveSignal = new ValveActuationSignal();
        var batchWriter = new EfCoreTelemetryBatchWriter(scopeFactory, ingestionOptions, NullLogger<EfCoreTelemetryBatchWriter>.Instance);
        using var ingestionWorker = new TelemetryIngestionWorker(
            ingestionOptions,
            backendMqtt,
            batchWriter,
            scopeFactory,
            valveSignal,
            NullLogger<TelemetryIngestionWorker>.Instance);

        var simOptions = Options.Create(new SoilSimulatorOptions
        {
            Enabled = true,
            SimulatedTickMinutes = 30,
            MqttHost = "127.0.0.1",
            MqttPort = 1883,
            ClientId = $"agritech-sim-306-it-{Guid.NewGuid():N}",
            Username = "agritech_simulator",
            Password = SimulatorPassword
        });

        using var simPublisher = new MosquittoTelemetryPublisher(simOptions, NullLogger<MosquittoTelemetryPublisher>.Instance);
        var parcelContext = new SimulatedParcelContext(
            ParcelId: parcelId,
            ParcelName: "Back306-Test-Parcel",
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

        using var simulator = new SoilTelemetrySimulatorWorker(
            simOptions,
            new SoilPhysicsEngine(),
            sp.GetRequiredService<ICropPhenologyService>(),
            new SingleParcelSource(parcelContext),
            simPublisher,
            NullLogger<SoilTelemetrySimulatorWorker>.Instance,
            initialSimulatedClockUtc: new DateTimeOffset(2026, 7, 15, 11, 0, 0, TimeSpan.Zero));

        using var valveReg = simPublisher.RegisterValveCommandHandler(simulator.HandleValveCommandAsync);

        try
        {
            await backendMqtt.StartAsync(cts.Token);
            await ingestionWorker.StartAsync(cts.Token);

            var connectDeadline = DateTime.UtcNow.AddSeconds(10);
            while (DateTime.UtcNow < connectDeadline && !backendMqtt.GetStatus().IsSubscribedToTelemetry)
            {
                await Task.Delay(50, cts.Token);
            }
            Assert.True(backendMqtt.GetStatus().IsSubscribedToTelemetry);

            // 2. Warmup tick (auto-provisions virtual SensorNode on cache miss) + steady-state tick measuring < 50 ms SLA
            await simulator.ExecuteTickAsync(cts.Token);
            var waitWarmup = DateTime.UtcNow.AddSeconds(5);
            while (DateTime.UtcNow < waitWarmup && ingestionWorker.GetStatus().TotalRowsPersisted < 1)
            {
                await Task.Delay(20, cts.Token);
            }
            Assert.True(ingestionWorker.GetStatus().TotalRowsPersisted >= 1);

            await simulator.ExecuteTickAsync(cts.Token);
            var waitSteady = DateTime.UtcNow.AddSeconds(5);
            while (DateTime.UtcNow < waitSteady && ingestionWorker.GetStatus().TotalRowsPersisted < 2)
            {
                await Task.Delay(20, cts.Token);
            }

            // AC1: Steady-state MQTT message persisted to PostgreSQL sensor_telemetry in < 50 ms
            var ingestStatus = ingestionWorker.GetStatus();
            Assert.True(ingestStatus.TotalRowsPersisted >= 2);
            Assert.True(ingestStatus.LastPersistenceLatencyMs < 50.0,
                $"Expected steady-state DB persistence latency < 50 ms, actual={ingestStatus.LastPersistenceLatencyMs:F2} ms.");

            decimal moistureBeforeValve = simulator.GetStatus().Parcels.Single().SoilMoisturePct;

            // 3. Insert PENDING irrigation_event -> ValveActuatorService transitions PENDING -> IN_PROGRESS + publishes VALVE_TRIGGER_OPEN
            Guid eventId;
            using (var scope = scopeFactory.CreateScope())
            {
                var db = scope.ServiceProvider.GetRequiredService<AgriTechDbContext>();
                var pending = new IrrigationEvent
                {
                    Id = Guid.NewGuid(),
                    ParcelId = parcelId,
                    TriggerType = IrrigationEventConstants.TriggerAutomatedDeficit,
                    Status = IrrigationEventConstants.StatusPending,
                    DeficitDepthMm = 50.0m,
                    ScheduledStart = DateTime.UtcNow.AddSeconds(-5),
                    DurationMinutes = 60,
                    WaterVolumeLiters = 568_181.82m,
                    FlowRateLpm = 200.0m,
                    Reason = IrrigationEventConstants.ReasonMadExceededDeficitRecovery
                };
                eventId = pending.Id;
                db.IrrigationEvents.Add(pending);
                await db.SaveChangesAsync(cts.Token);

                var actuator = new ValveActuatorService(
                    db,
                    backendMqtt,
                    sp.GetRequiredService<ICropPhenologyService>(),
                    scope.ServiceProvider.GetRequiredService<IIrrigationSchedulingEngine>(),
                    valveSignal,
                    ingestionOptions,
                    NullLogger<ValveActuatorService>.Instance);

                var openCycle = await actuator.ProcessLifecycleCycleAsync(DateTime.UtcNow, cts.Token);
                Assert.Equal(1, openCycle.EventsOpened);

                var openedRow = await db.IrrigationEvents.AsNoTracking().FirstAsync(e => e.Id == eventId, cts.Token);
                Assert.Equal(IrrigationEventConstants.StatusInProgress, openedRow.Status);
                Assert.NotNull(openedRow.ActualStart);
            }

            // Wait for simulator's MosquittoTelemetryPublisher to receive VALVE_TRIGGER_OPEN on agri/actuator/{parcelId}/valve
            var waitValve = DateTime.UtcNow.AddSeconds(5);
            while (DateTime.UtcNow < waitValve && simulator.GetStatus().ActiveValveCount == 0)
            {
                await Task.Delay(50, cts.Token);
            }
            Assert.Equal(1, simulator.GetStatus().ActiveValveCount);

            // 4. AC2: Subsequent simulator tick visibly increases virtual soil moisture toward Field Capacity
            await simulator.ExecuteTickAsync(cts.Token);
            decimal moistureAfterValveTick = simulator.GetStatus().Parcels.Single().SoilMoisturePct;
            Assert.True(moistureAfterValveTick > moistureBeforeValve + 2.0m,
                $"Expected visible soil moisture rebound on next tick: {moistureBeforeValve}% -> {moistureAfterValveTick}%.");

            // 5. Advance lifecycle past 60 min duration -> IN_PROGRESS -> COMPLETED + publishes VALVE_TRIGGER_CLOSE
            using (var scope = scopeFactory.CreateScope())
            {
                var db = scope.ServiceProvider.GetRequiredService<AgriTechDbContext>();
                var actuator = new ValveActuatorService(
                    db,
                    backendMqtt,
                    sp.GetRequiredService<ICropPhenologyService>(),
                    scope.ServiceProvider.GetRequiredService<IIrrigationSchedulingEngine>(),
                    valveSignal,
                    ingestionOptions,
                    NullLogger<ValveActuatorService>.Instance);

                var closeCycle = await actuator.ProcessLifecycleCycleAsync(DateTime.UtcNow.AddMinutes(65), cts.Token);
                Assert.Equal(1, closeCycle.EventsCompleted);

                var completedRow = await db.IrrigationEvents.AsNoTracking().FirstAsync(e => e.Id == eventId, cts.Token);
                Assert.Equal(IrrigationEventConstants.StatusCompleted, completedRow.Status);
                Assert.NotNull(completedRow.CompletedAt);

                // Also verify persisted sensor_telemetry rows in PostgreSQL
                int persistedDbRows = await db.SensorTelemetries.CountAsync(t => t.ParcelId == parcelId, cts.Token);
                Assert.True(persistedDbRows >= 2);
            }
        }
        finally
        {
            await simPublisher.DisconnectAsync(CancellationToken.None);
            await ingestionWorker.StopAsync(CancellationToken.None);
            await backendMqtt.StopAsync(CancellationToken.None);

            // Clean up temporary field (cascades parcel, sensor_nodes, sensor_telemetry, irrigation_events)
            using var cleanupScope = scopeFactory.CreateScope();
            var db = cleanupScope.ServiceProvider.GetRequiredService<AgriTechDbContext>();
            await db.Fields.Where(f => f.Id == fieldId).ExecuteDeleteAsync();
        }
    }

    [Fact]
    public async Task GetParcelTelemetrySeries_IncludesAcceleratedFutureClockSimulatorReadings()
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(30));

        var connStr = Environment.GetEnvironmentVariable("DB_CONNECTION_STRING") ?? DefaultConnectionString;
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddDbContext<AgriTechDbContext>(o =>
            o.UseNpgsql(connStr, npgsql => npgsql.UseNetTopologySuite()));
        var configPath = Path.Combine(AppContext.BaseDirectory, "Configuration", "crop_growth_stages.json");
        services.AddSingleton<ICropPhenologyService>(_ => new CropPhenologyService(
            Options.Create(new CropPhenologyOptions { ConfigFilePath = configPath }),
            NullLogger<CropPhenologyService>.Instance));
        services.AddScoped<IIrrigationSchedulingEngine, IrrigationSchedulingEngine>();

        using var sp = services.BuildServiceProvider();
        var scopeFactory = sp.GetRequiredService<IServiceScopeFactory>();

        var fieldId = Guid.NewGuid();
        var parcelId = Guid.NewGuid();
        var nodeId = Guid.NewGuid();
        var gf = new GeometryFactory(new PrecisionModel(), 4326);

        try
        {
            using (var scope = scopeFactory.CreateScope())
            {
                var db = scope.ServiceProvider.GetRequiredService<AgriTechDbContext>();
                var ownerId = await db.Users.Select(u => u.Id).FirstAsync(cts.Token);
                var crop = await db.Crops.AsNoTracking().FirstAsync(cts.Token);
                var fieldPoly = gf.CreatePolygon(new[]
                {
                    new Coordinate(32.59, 37.99),
                    new Coordinate(32.61, 37.99),
                    new Coordinate(32.61, 38.01),
                    new Coordinate(32.59, 38.01),
                    new Coordinate(32.59, 37.99)
                });
                var parcelPoly = gf.CreatePolygon(new[]
                {
                    new Coordinate(32.595, 37.995),
                    new Coordinate(32.600, 37.995),
                    new Coordinate(32.600, 38.000),
                    new Coordinate(32.595, 38.000),
                    new Coordinate(32.595, 37.995)
                });

                db.Fields.Add(new Field
                {
                    Id = fieldId,
                    OwnerId = ownerId,
                    Name = $"FutureClockTestField-{fieldId:N}"[..36],
                    LocationName = "Test",
                    BoundaryGeom = fieldPoly
                });
                db.Parcels.Add(new Parcel
                {
                    Id = parcelId,
                    FieldId = fieldId,
                    CropId = crop.Id,
                    SoilProfileId = "sandy_loam",
                    Name = "Future Clock Parcel",
                    BoundaryGeom = parcelPoly,
                    PlantingDate = DateOnly.FromDateTime(DateTime.UtcNow.AddDays(-60)),
                    SystemFlowRateLpm = 500.0m,
                    IrrigationEfficiency = 0.88m
                });
                db.SensorNodes.Add(new SensorNode
                {
                    Id = nodeId,
                    ParcelId = parcelId,
                    HardwareUid = $"sim-future-{parcelId:N}"[..24],
                    GeomPoint = gf.CreatePoint(new Coordinate(32.5975, 37.9975)),
                    IsVirtual = true
                });

                var futureBase = DateTime.UtcNow.AddHours(4);
                db.SensorTelemetries.AddRange(
                    new SensorTelemetry
                    {
                        NodeId = nodeId,
                        ParcelId = parcelId,
                        Timestamp = futureBase,
                        SoilMoisturePct = 21.5m,
                        SoilTempC = 19.2m,
                        BatteryVoltage = 4.05m
                    },
                    new SensorTelemetry
                    {
                        NodeId = nodeId,
                        ParcelId = parcelId,
                        Timestamp = futureBase.AddHours(1),
                        SoilMoisturePct = 20.8m,
                        SoilTempC = 19.8m,
                        BatteryVoltage = 4.04m
                    });
                await db.SaveChangesAsync(cts.Token);

                using var valveSignal = new ValveActuationSignal();
                var mqtt = new MqttClientService(
                    Options.Create(new MqttOptions { Enabled = false }),
                    NullLogger<MqttClientService>.Instance);

                var actuator = new ValveActuatorService(
                    db,
                    mqtt,
                    sp.GetRequiredService<ICropPhenologyService>(),
                    scope.ServiceProvider.GetRequiredService<IIrrigationSchedulingEngine>(),
                    valveSignal,
                    Options.Create(new TelemetryIngestionOptions()),
                    NullLogger<ValveActuatorService>.Instance);

                var series24h = await actuator.GetParcelTelemetrySeriesAsync(parcelId, "24h", cts.Token);
                var series7d = await actuator.GetParcelTelemetrySeriesAsync(parcelId, "7d", cts.Token);

                Assert.NotNull(series24h);
                Assert.NotNull(series7d);
                Assert.Contains(series24h!.Points, p => !p.IsForecast && p.SoilMoisturePct == 20.8m);
                Assert.Contains(series7d!.Points, p => !p.IsForecast && p.SoilMoisturePct == 20.8m);
            }
        }
        finally
        {
            using var cleanupScope = scopeFactory.CreateScope();
            var db = cleanupScope.ServiceProvider.GetRequiredService<AgriTechDbContext>();
            await db.Fields.Where(f => f.Id == fieldId).ExecuteDeleteAsync();
        }
    }

    private sealed class SingleParcelSource(SimulatedParcelContext ctx) : ISimulatorParcelSource
    {
        public Task<IReadOnlyList<SimulatedParcelContext>> LoadActiveParcelsAsync(
            DateOnly simulatedDate,
            IReadOnlySet<Guid>? alreadyInitializedParcelIds = null,
            CancellationToken cancellationToken = default)
            => Task.FromResult<IReadOnlyList<SimulatedParcelContext>>(new[] { ctx });
    }
}
