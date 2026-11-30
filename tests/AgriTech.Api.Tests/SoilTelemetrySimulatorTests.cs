using AgriTech.Api.Configuration;
using AgriTech.Api.Controllers;
using AgriTech.Api.Messaging;
using AgriTech.Api.Services;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.FileProviders;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using MQTTnet;
using MQTTnet.Diagnostics.PacketInspection;
using MQTTnet.Formatter;
using MQTTnet.Protocol;
using Xunit;

namespace AgriTech.Api.Tests;

public class SoilTelemetrySimulatorTests
{
    private readonly SoilPhysicsEngine _physics = new();

    // ─────────────────────────────────────────────────────────────────────────
    // 1. Diurnal Sinusoidal Temperature & Humidity Equations
    //    T(t) = T_avg + deltaT * sin((2 * pi * (t - 9)) / 24)
    // ─────────────────────────────────────────────────────────────────────────

    [Fact]
    public void ComputeDiurnalTemperature_MatchesExactSinusoidalEquationAtKeyLandmarks()
    {
        // T_min = 14°C, T_max = 28°C => T_avg = 21°C, deltaT = 7°C
        Assert.Equal(14.00m, _physics.ComputeDiurnalTemperature(3.0, 14m, 28m));  // Pre-dawn trough: sin(-pi/2) = -1
        Assert.Equal(21.00m, _physics.ComputeDiurnalTemperature(9.0, 14m, 28m));  // Morning inflection: sin(0) = 0
        Assert.Equal(28.00m, _physics.ComputeDiurnalTemperature(15.0, 14m, 28m)); // Afternoon peak: sin(+pi/2) = +1
        Assert.Equal(21.00m, _physics.ComputeDiurnalTemperature(21.0, 14m, 28m)); // Evening inflection: sin(pi) = 0

        // 00:00 and 24:00 must wrap identically: sin(-9*2*pi/24) = sin(-3*pi/4) = -sqrt(2)/2
        decimal expectedMidnight = Math.Round(21m + 7m * (decimal)Math.Sin(-3.0 * Math.PI / 4.0), 2, MidpointRounding.AwayFromZero);
        Assert.Equal(expectedMidnight, _physics.ComputeDiurnalTemperature(0.0, 14m, 28m));
        Assert.Equal(expectedMidnight, _physics.ComputeDiurnalTemperature(24.0, 14m, 28m));

        // Direct mean/amplitude overload matches min/max overload
        Assert.Equal(28.00m, _physics.ComputeDiurnalTemperatureFromMean(15.0, 21m, 7m));

        // Validation guards
        Assert.Throws<ArgumentOutOfRangeException>(() => _physics.ComputeDiurnalTemperature(12.0, 30m, 20m));
        Assert.Throws<ArgumentOutOfRangeException>(() => _physics.ComputeDiurnalTemperatureFromMean(double.NaN, 20m, 5m));
    }

    [Fact]
    public void ComputeDiurnalHumidity_InvertsTemperaturePhaseAndStaysClamped()
    {
        decimal dawnHumidity = _physics.ComputeDiurnalHumidity(3.0, 60m);
        decimal afternoonHumidity = _physics.ComputeDiurnalHumidity(15.0, 60m);
        decimal morningHumidity = _physics.ComputeDiurnalHumidity(9.0, 60m);

        Assert.True(dawnHumidity > morningHumidity);
        Assert.True(morningHumidity > afternoonHumidity);
        Assert.InRange(dawnHumidity, SoilPhysicsEngine.MinHumidityPct, SoilPhysicsEngine.MaxHumidityPct);
        Assert.InRange(afternoonHumidity, SoilPhysicsEngine.MinHumidityPct, SoilPhysicsEngine.MaxHumidityPct);
    }

    // ─────────────────────────────────────────────────────────────────────────
    // 2. Solar-Weighted ETc Conservation, Midnight Crossing & Stress Attenuation
    // ─────────────────────────────────────────────────────────────────────────

    [Theory]
    [InlineData(5)]
    [InlineData(15)]
    [InlineData(30)]
    [InlineData(60)]
    public void ComputeTickEtcFraction_ConservesFullDailyEtcAndIsZeroAtNight(int tickMinutes)
    {
        double durationHours = tickMinutes / 60.0;
        int ticksPerDay = (24 * 60) / tickMinutes;
        double sum = 0.0;

        for (int i = 0; i < ticksPerDay; i++)
        {
            double startHour = i * durationHours;
            double endHour = startHour + durationHours;
            double frac = _physics.ComputeTickEtcFraction(startHour, durationHours, solarDayStartHour: 6.0, solarDayEndHour: 18.0);

            if (endHour <= 6.0 || startHour >= 18.0)
            {
                Assert.Equal(0.0, frac);
            }
            else
            {
                Assert.True(frac > 0.0, $"Expected positive ETc fraction for [{startHour}, {endHour}].");
            }

            sum += frac;
        }

        Assert.InRange(sum, 0.999999, 1.000001);
    }

    [Fact]
    public void SoilPhysicsEngine_HandlesMidnightCrossingWaterStressAndInvalidBounds()
    {
        // Midnight-crossing nighttime interval [23:30 -> 00:30] has exact 0 ETc
        Assert.Equal(0.0, _physics.ComputeTickEtcFraction(23.5, 1.0, 6.0, 18.0));

        // Sunset-crossing interval [17:30 -> 19:30] equals pure [17:30 -> 18:00]
        double sunsetCross = _physics.ComputeTickEtcFraction(17.5, 2.0, 6.0, 18.0);
        double sunsetOnly = _physics.ComputeTickEtcFraction(17.5, 0.5, 6.0, 18.0);
        Assert.InRange(Math.Abs(sunsetCross - sunsetOnly), 0.0, 1e-12);

        // Below Wilting Point (WP=12%, residual floor=6%): ETc is stress-attenuated and never drops below 6%
        var midDayNormal = _physics.AdvanceSoilMoisture(new SoilMoistureStepInput(
            CurrentMoisturePct: 24.0m,
            DailyEtcMm: 6.0m,
            StartHourOfDay: 11.5,
            DurationHours: 1.0,
            EffectiveRootDepthMeters: 0.60m,
            FieldCapacityPct: 32.0m,
            WiltingPointPct: 12.0m,
            SaturationPct: 45.0m,
            HydraulicConductivityMmPerHour: 15.0m));

        var midDayStressed = _physics.AdvanceSoilMoisture(new SoilMoistureStepInput(
            CurrentMoisturePct: 9.0m, // Halfway between WP (12%) and residual floor (6%)
            DailyEtcMm: 6.0m,
            StartHourOfDay: 11.5,
            DurationHours: 1.0,
            EffectiveRootDepthMeters: 0.60m,
            FieldCapacityPct: 32.0m,
            WiltingPointPct: 12.0m,
            SaturationPct: 45.0m,
            HydraulicConductivityMmPerHour: 15.0m));

        Assert.True(midDayStressed.TickEtcMm > 0m);
        Assert.True(midDayStressed.TickEtcMm < midDayNormal.TickEtcMm);
        Assert.True(midDayStressed.NextMoisturePct >= 6.0m);

        // At residual floor, ETc extraction stops completely
        var atFloor = _physics.AdvanceSoilMoisture(new SoilMoistureStepInput(
            CurrentMoisturePct: 6.0m,
            DailyEtcMm: 6.0m,
            StartHourOfDay: 12.0,
            DurationHours: 1.0,
            EffectiveRootDepthMeters: 0.60m,
            FieldCapacityPct: 32.0m,
            WiltingPointPct: 12.0m,
            SaturationPct: 45.0m,
            HydraulicConductivityMmPerHour: 15.0m));
        Assert.Equal(0m, atFloor.TickEtcMm);
        Assert.Equal(6.0m, atFloor.NextMoisturePct);

        // Reject negative WiltingPointPct or SaturationPct > 100
        Assert.Throws<ArgumentOutOfRangeException>(() => _physics.AdvanceSoilMoisture(new SoilMoistureStepInput(
            20m, 5m, 12.0, 1.0, 0.6m, 32m, -1m, 45m, 10m)));
        Assert.Throws<ArgumentOutOfRangeException>(() => _physics.AdvanceSoilMoisture(new SoilMoistureStepInput(
            20m, 5m, 12.0, 1.0, 0.6m, 32m, 12m, 105m, 10m)));
    }

    // ─────────────────────────────────────────────────────────────────────────
    // 3. AC1: Continuous Daytime Soil Moisture Decay & Nighttime Stabilization
    // ─────────────────────────────────────────────────────────────────────────

    [Theory]
    [InlineData(60)] // 1 simulated hour/tick (24 ticks/day)
    [InlineData(15)] // 15 simulated min/tick (96 ticks/day)
    [InlineData(5)]  // 5 simulated min/tick (288 ticks/day)
    public async Task SimulatorWorker_DaylightMoistureDecreasesContinuouslyAndNighttimeStabilizes(int tickMinutes)
    {
        var parcelId = Guid.NewGuid();
        var parcel = CreateTestParcel(parcelId, dailyEt0Mm: 5.0m, dailyRainMm: 0m, fcPct: 32.0m, wpPct: 12.0m);
        var source = new InMemoryParcelSource(new[] { parcel });
        var publisher = new RecordingSimulatorPublisher();
        var phenology = CreatePhenologyService();

        var options = Options.Create(new SoilSimulatorOptions
        {
            Enabled = true,
            SimulatedTickMinutes = tickMinutes,
            InitialAvailableWaterFraction = 0.90m, // Starts at 12 + 0.9*(32-12) = 30.0% VWC
            InitialBatteryVoltage = 4.15m,
            MinBatteryVoltage = 3.20m,
            BatteryDischargeVoltsPerDay = 0.010m,
            BatteryTxDrawVoltsPerPacket = 0.0001m,
            SolarDayStartHour = 6.0,
            SolarDayEndHour = 18.0
        });

        var startUtc = new DateTimeOffset(2026, 7, 15, 6, 0, 0, TimeSpan.Zero);
        using var worker = new SoilTelemetrySimulatorWorker(
            options,
            _physics,
            phenology,
            source,
            publisher,
            NullLogger<SoilTelemetrySimulatorWorker>.Instance,
            initialSimulatedClockUtc: startUtc);

        int ticksPerDay = (24 * 60) / tickMinutes;
        decimal previousPublishedMoisture = 30.0m;
        decimal daylightStartMoisture = 30.0m;
        decimal sunsetMoisture = 0m;
        decimal midnightMoisture = 0m;
        decimal nextDawnMoisture = 0m;

        for (int i = 0; i < ticksPerDay; i++)
        {
            var summary = await worker.ExecuteTickAsync();
            Assert.Equal(1, summary.ParcelsProcessed);
            Assert.Equal(1, summary.PacketsPublished);
            Assert.Equal(0, summary.PublishFailures);

            var latestPacket = publisher.Packets[^1];
            double tickStartHour = summary.TickStartUtc.TimeOfDay.TotalHours;
            double tickEndHour = summary.TickEndUtc.TimeOfDay.TotalHours;

            bool isDaylight = tickStartHour >= 6.0 && tickStartHour < 18.0;
            if (isDaylight)
            {
                // Rounded 2-decimal moisture must remain monotonically non-increasing across daylight
                Assert.True(latestPacket.SoilMoisturePct <= previousPublishedMoisture);
            }

            if (tickEndHour == 18.0)
            {
                sunsetMoisture = latestPacket.SoilMoisturePct;
            }
            else if (tickEndHour == 0.0)
            {
                midnightMoisture = latestPacket.SoilMoisturePct;
            }
            else if (i == ticksPerDay - 1)
            {
                nextDawnMoisture = latestPacket.SoilMoisturePct;
            }

            previousPublishedMoisture = latestPacket.SoilMoisturePct;
        }

        Assert.True(sunsetMoisture < daylightStartMoisture - 0.50m,
            $"Expected substantial daytime moisture drop; start={daylightStartMoisture}%, sunset={sunsetMoisture}%.");

        // Exact stabilization across nighttime hours (18:00 -> 00:00 -> 06:00)
        Assert.Equal(sunsetMoisture, midnightMoisture);
        Assert.Equal(sunsetMoisture, nextDawnMoisture);

        // Diurnal temperature landmarks
        var tempAt15 = publisher.Packets.Single(p => p.Timestamp.Hour == 15 && p.Timestamp.Minute == 0).SoilTemperatureC;
        var tempAt03 = publisher.Packets.Single(p => p.Timestamp.Hour == 3 && p.Timestamp.Minute == 0).SoilTemperatureC;
        Assert.Equal(28.00m, tempAt15);
        Assert.Equal(14.00m, tempAt03);

        // Battery discharged monotonically over 24h without dropping below MinBatteryVoltage
        Assert.True(publisher.Packets[^1].BatteryVoltage < publisher.Packets[0].BatteryVoltage);
        Assert.True(publisher.Packets[^1].BatteryVoltage >= 3.20m);
    }

    // ─────────────────────────────────────────────────────────────────────────
    // 4. Irrigation Rebound (TODO-306 Hook) & Gravitational Drainage Above FC
    // ─────────────────────────────────────────────────────────────────────────

    [Fact]
    public async Task SimulatorWorker_IrrigationReboundAndGravitationalDrainageBehavePhysically()
    {
        var parcelId = Guid.NewGuid();
        var parcel = CreateTestParcel(parcelId, dailyEt0Mm: 4.0m, dailyRainMm: 0m, fcPct: 32.0m, wpPct: 12.0m, satPct: 45.0m, ksatMmPerHour: 10.0m);
        var source = new InMemoryParcelSource(new[] { parcel });
        var publisher = new RecordingSimulatorPublisher();

        using var worker = new SoilTelemetrySimulatorWorker(
            Options.Create(new SoilSimulatorOptions { Enabled = true, SimulatedTickMinutes = 60, InitialAvailableWaterFraction = 0.50m }),
            _physics,
            CreatePhenologyService(),
            source,
            publisher,
            NullLogger<SoilTelemetrySimulatorWorker>.Instance,
            initialSimulatedClockUtc: new DateTimeOffset(2026, 7, 15, 22, 0, 0, TimeSpan.Zero));

        await worker.ExecuteTickAsync();
        decimal beforeIrrigation = publisher.Packets[^1].SoilMoisturePct;
        Assert.Equal(22.00m, beforeIrrigation);

        Assert.True(worker.QueueIrrigationRebound(parcelId, 100.0m));
        Assert.False(worker.QueueIrrigationRebound(Guid.NewGuid(), 10.0m));
        Assert.False(worker.QueueIrrigationRebound(parcelId, -5.0m));

        await worker.ExecuteTickAsync();
        decimal afterIrrigation = publisher.Packets[^1].SoilMoisturePct;
        Assert.True(afterIrrigation > beforeIrrigation + 10.0m, $"Expected strong rebound, got {beforeIrrigation}% -> {afterIrrigation}%.");
        Assert.True(afterIrrigation <= 45.0m);

        await worker.ExecuteTickAsync();
        decimal afterDrainage = publisher.Packets[^1].SoilMoisturePct;
        Assert.True(afterDrainage < afterIrrigation);
        Assert.True(afterDrainage >= 32.0m);
    }

    // ─────────────────────────────────────────────────────────────────────────
    // 5. AC2: 72-Hour (864 Five-Minute Ticks) Memory-Leak & Pruning Soak Test
    // ─────────────────────────────────────────────────────────────────────────

    [Fact]
    public async Task SimulatorWorker_72HourFiveMinuteLoop_PublishesConsistentlyWithBoundedMemoryAndPruning()
    {
        var initialParcels = Enumerable.Range(0, 10)
            .Select(i => CreateTestParcel(Guid.NewGuid(), dailyEt0Mm: 4.5m + (i * 0.1m), dailyRainMm: 0m))
            .ToList();

        var source = new InMemoryParcelSource(initialParcels);
        var publisher = new CountingSimulatorPublisher();

        using var worker = new SoilTelemetrySimulatorWorker(
            Options.Create(new SoilSimulatorOptions
            {
                Enabled = true,
                SimulatedTickMinutes = 5,
                ParcelRefreshIntervalTicks = 24
            }),
            _physics,
            CreatePhenologyService(),
            source,
            publisher,
            NullLogger<SoilTelemetrySimulatorWorker>.Instance,
            initialSimulatedClockUtc: new DateTimeOffset(2026, 7, 15, 0, 0, 0, TimeSpan.Zero));

        // Tick 1 loads initial parcels; Tick 25 triggers the first periodic refresh with alreadyInitializedParcelIds
        const int warmupTicks = 25;
        for (int i = 0; i < warmupTicks; i++)
        {
            await worker.ExecuteTickAsync();
        }

        // Subsequent refreshes must pass alreadyInitializedParcelIds so historical sensor_telemetry is not re-queried
        Assert.Equal(10, source.LastInitializedSetCount);

        GC.Collect();
        GC.WaitForPendingFinalizers();
        GC.Collect();
        long baselineMemoryBytes = GC.GetTotalMemory(forceFullCollection: true);

        const int soakTicks = 288 * 3;
        for (int i = 0; i < soakTicks; i++)
        {
            var summary = await worker.ExecuteTickAsync();
            Assert.Equal(10, summary.ParcelsProcessed);
            Assert.Equal(10, summary.PacketsPublished);
            Assert.Equal(0, summary.PublishFailures);
        }

        GC.Collect();
        GC.WaitForPendingFinalizers();
        GC.Collect();
        long afterSoakMemoryBytes = GC.GetTotalMemory(forceFullCollection: true);
        long heapGrowthBytes = afterSoakMemoryBytes - baselineMemoryBytes;

        Assert.Equal((warmupTicks + soakTicks) * 10L, publisher.PublishedPacketCount);
        Assert.Equal(warmupTicks + soakTicks, worker.GetStatus().TotalTicksExecuted);
        Assert.Equal(10, worker.GetStatus().ActiveParcelCount);
        Assert.True(heapGrowthBytes < 2 * 1024 * 1024,
            $"Unexpected heap growth across 72h soak test: {heapGrowthBytes:N0} bytes.");

        // Verify removed parcels are pruned cleanly from active state
        source.ReplaceParcels(initialParcels.Take(4).ToList());
        for (int i = 0; i < 24; i++)
        {
            await worker.ExecuteTickAsync();
        }
        Assert.Equal(4, worker.GetStatus().ActiveParcelCount);
    }

    // ─────────────────────────────────────────────────────────────────────────
    // 6. EfCoreSimulatorParcelSource Normalization & MosquittoPublisher Backoff
    // ─────────────────────────────────────────────────────────────────────────

    [Fact]
    public void EfCoreSimulatorParcelSource_NormalizesFractionsMalformedBoundsAndNodeIds()
    {
        // Fractions (<= 1.0) scale to volumetric percentage
        Assert.Equal(32.0m, EfCoreSimulatorParcelSource.NormalizeToPercent(0.32m, 30.0m));
        Assert.Equal(45.0m, EfCoreSimulatorParcelSource.NormalizeToPercent(45.0m, 40.0m));
        Assert.Equal(100.0m, EfCoreSimulatorParcelSource.NormalizeToPercent(150.0m, 40.0m));
        Assert.Equal(30.0m, EfCoreSimulatorParcelSource.NormalizeToPercent(0m, 30.0m));

        // Normal DB fractions (sandy_loam)
        var (fc, wp, sat) = EfCoreSimulatorParcelSource.NormalizeSoilBounds(0.32m, 0.12m, 0.45m);
        Assert.Equal(32.0m, fc);
        Assert.Equal(12.0m, wp);
        Assert.Equal(45.0m, sat);

        // Malformed DB bounds (FC <= 1.0% and WP >= FC and Sat < FC) still produce strictly valid 0 <= WP < FC <= Sat <= 100
        var (badFc, badWp, badSat) = EfCoreSimulatorParcelSource.NormalizeSoilBounds(0.005m, 0.50m, 0.01m);
        Assert.True(badWp >= 0m && badWp < badFc && badFc <= badSat && badSat <= 100m);

        var parcelId = Guid.Parse("8d3e9f4a-7b2c-4e89-a1d2-9c3f5e7b1a0d");
        Assert.Equal("sim-node-8d3e9f4a-01", EfCoreSimulatorParcelSource.BuildDeterministicVirtualNodeId(parcelId));
    }

    [Fact]
    public async Task MosquittoTelemetryPublisher_ReusesConnectionHandlesBackoffAndShutdownCleanly()
    {
        var fakeClient = new FakeSimulatorMqttClient(failFirstConnect: true);
        using var publisher = new MosquittoTelemetryPublisher(
            Options.Create(new SoilSimulatorOptions
            {
                MqttHost = "mosquitto",
                MqttPort = 1883,
                ClientId = "agritech-soil-simulator",
                Username = "agritech_simulator",
                Password = "sim_secret",
                ReconnectInitialDelaySeconds = 1,
                ReconnectMaxDelaySeconds = 2
            }),
            NullLogger<MosquittoTelemetryPublisher>.Instance,
            fakeClient);

        var opts = publisher.BuildClientOptions();
        Assert.Equal("agritech-soil-simulator", opts.ClientId);
        Assert.Equal(MqttProtocolVersion.V500, opts.ProtocolVersion);
        Assert.True(opts.CleanSession);
        Assert.Equal(0u, opts.SessionExpiryInterval);
        Assert.NotNull(opts.Credentials);

        await Assert.ThrowsAsync<ArgumentException>(() => publisher.PublishTelemetryAsync(new SensorTelemetryMessage
        {
            ParcelId = Guid.Empty,
            NodeId = "sim-1",
            Timestamp = DateTimeOffset.UtcNow
        }));

        var parcelId = Guid.NewGuid();
        var sampleMsg = new SensorTelemetryMessage
        {
            NodeId = "sim-node-01",
            ParcelId = parcelId,
            Timestamp = new DateTimeOffset(2026, 7, 15, 12, 0, 0, TimeSpan.Zero),
            SoilMoisturePct = 28.0m,
            SoilTemperatureC = 20.0m,
            AmbientHumidityPct = 55.0m,
            BatteryVoltage = 4.10m
        };

        // 1st attempt fails -> triggers backoff window (1.0 - 1.25s)
        Assert.False(await publisher.PublishTelemetryAsync(sampleMsg));
        Assert.Equal(1, fakeClient.ConnectCalls);

        // Immediate retry within backoff window must NOT hammer ConnectAsync
        Assert.False(await publisher.PublishTelemetryAsync(sampleMsg));
        Assert.Equal(1, fakeClient.ConnectCalls);

        // Wait past max jittered backoff (1.25s) -> recovers and reuses single connection across 24 publishes
        await Task.Delay(TimeSpan.FromMilliseconds(1350));

        for (int h = 0; h < 24; h++)
        {
            bool ok = await publisher.PublishTelemetryAsync(new SensorTelemetryMessage
            {
                NodeId = "sim-node-01",
                ParcelId = parcelId,
                Timestamp = new DateTimeOffset(2026, 7, 15, h, 0, 0, TimeSpan.Zero),
                SoilMoisturePct = 28.0m - (h * 0.05m),
                SoilTemperatureC = 20.0m,
                AmbientHumidityPct = 55.0m,
                BatteryVoltage = 4.10m
            });
            Assert.True(ok);
        }

        Assert.Equal(2, fakeClient.ConnectCalls); // 1 failed + 1 recovered
        Assert.Equal(24, fakeClient.PublishCalls);
        Assert.Equal(24, publisher.PublishedPacketCount);
        Assert.True(publisher.IsConnected);

        // Graceful disconnect sets shutdown flag and rejects further publishes cleanly
        await publisher.DisconnectAsync();
        Assert.False(publisher.IsConnected);
        Assert.False(await publisher.PublishTelemetryAsync(sampleMsg));

        publisher.Dispose();
        publisher.Dispose();
    }

    // ─────────────────────────────────────────────────────────────────────────
    // 7. SimulatorController Development vs Production Redaction
    // ─────────────────────────────────────────────────────────────────────────

    [Fact]
    public async Task SimulatorController_ExposesParcelsInDevelopmentAndRedactsInProduction()
    {
        var parcelId = Guid.NewGuid();
        var source = new InMemoryParcelSource(new[] { CreateTestParcel(parcelId, 5.0m, 0m) });
        using var worker = new SoilTelemetrySimulatorWorker(
            Options.Create(new SoilSimulatorOptions { Enabled = true, SimulatedTickMinutes = 30 }),
            _physics,
            CreatePhenologyService(),
            source,
            new CountingSimulatorPublisher(),
            NullLogger<SoilTelemetrySimulatorWorker>.Instance);

        await worker.ExecuteTickAsync();

        var devController = new SimulatorController(worker, new FakeHostEnvironment(Environments.Development));
        var devStatus = Assert.IsType<SimulatorStatusDto>(Assert.IsType<OkObjectResult>(devController.GetStatus().Result).Value);
        Assert.Equal(30, devStatus.SimulatedTickMinutes);
        Assert.Equal(1, devStatus.ActiveParcelCount);
        Assert.Single(devStatus.Parcels);

        var prodController = new SimulatorController(worker, new FakeHostEnvironment(Environments.Production));
        var prodStatus = Assert.IsType<SimulatorStatusDto>(Assert.IsType<OkObjectResult>(prodController.GetStatus().Result).Value);
        Assert.Equal(1, prodStatus.ActiveParcelCount);
        Assert.Empty(prodStatus.Parcels);
    }

    // ─────────────────────────────────────────────────────────────────────────
    // Test Helpers
    // ─────────────────────────────────────────────────────────────────────────

    private static ICropPhenologyService CreatePhenologyService()
    {
        var configPath = Path.Combine(AppContext.BaseDirectory, "Configuration", "crop_growth_stages.json");
        return new CropPhenologyService(
            Options.Create(new CropPhenologyOptions { ConfigFilePath = configPath }),
            NullLogger<CropPhenologyService>.Instance);
    }

    private static SimulatedParcelContext CreateTestParcel(
        Guid parcelId,
        decimal dailyEt0Mm,
        decimal dailyRainMm,
        decimal fcPct = 32.0m,
        decimal wpPct = 12.0m,
        decimal satPct = 45.0m,
        decimal ksatMmPerHour = 15.0m) => new(
            ParcelId: parcelId,
            ParcelName: $"Parcel-{parcelId.ToString("N")[..4]}",
            NodeId: $"sim-node-{parcelId.ToString("N")[..8]}-01",
            CropName: "Tomato",
            PlantingDate: new DateOnly(2026, 4, 20),
            CropMaxRootDepthM: 0.70m,
            FallbackKc: 1.15m,
            FieldCapacityPct: fcPct,
            WiltingPointPct: wpPct,
            SaturationPct: satPct,
            HydraulicConductivityMmPerHour: ksatMmPerHour,
            DailyEt0Mm: dailyEt0Mm,
            DailyEffectiveRainMm: dailyRainMm,
            TempMinC: 14.0m,
            TempMaxC: 28.0m,
            MeanAmbientHumidityPct: 55.0m,
            LastObservedMoisturePct: null);

    private sealed class FakeHostEnvironment : IHostEnvironment
    {
        public FakeHostEnvironment(string environmentName) => EnvironmentName = environmentName;
        public string EnvironmentName { get; set; }
        public string ApplicationName { get; set; } = "AgriTech.Api.Tests";
        public string ContentRootPath { get; set; } = string.Empty;
        public IFileProvider ContentRootFileProvider { get; set; } = new NullFileProvider();
    }

    private sealed class InMemoryParcelSource : ISimulatorParcelSource
    {
        private IReadOnlyList<SimulatedParcelContext> _parcels;
        public int LastInitializedSetCount { get; private set; }
        public InMemoryParcelSource(IReadOnlyList<SimulatedParcelContext> parcels) => _parcels = parcels;
        public void ReplaceParcels(IReadOnlyList<SimulatedParcelContext> parcels) => _parcels = parcels;

        public Task<IReadOnlyList<SimulatedParcelContext>> LoadActiveParcelsAsync(
            DateOnly simulatedDate,
            IReadOnlySet<Guid>? alreadyInitializedParcelIds = null,
            CancellationToken cancellationToken = default)
        {
            LastInitializedSetCount = alreadyInitializedParcelIds?.Count ?? 0;
            return Task.FromResult(_parcels);
        }
    }

    private sealed class RecordingSimulatorPublisher : ISimulatorMqttPublisher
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
        public IDisposable RegisterValveCommandHandler(Func<ValveActuationCommand, CancellationToken, Task> handler) => NoOpDisposable.Instance;
        public Task DisconnectAsync(CancellationToken cancellationToken = default) => Task.CompletedTask;
        public void Dispose() { }
    }

    private sealed class CountingSimulatorPublisher : ISimulatorMqttPublisher
    {
        private long _count;
        public bool IsConnected => true;
        public long PublishedPacketCount => Interlocked.Read(ref _count);
        public Task<bool> EnsureConnectedAsync(CancellationToken cancellationToken = default) => Task.FromResult(true);
        public Task<bool> PublishTelemetryAsync(SensorTelemetryMessage telemetry, CancellationToken cancellationToken = default)
        {
            Interlocked.Increment(ref _count);
            return Task.FromResult(true);
        }
        public IDisposable RegisterValveCommandHandler(Func<ValveActuationCommand, CancellationToken, Task> handler) => NoOpDisposable.Instance;
        public Task DisconnectAsync(CancellationToken cancellationToken = default) => Task.CompletedTask;
        public void Dispose() { }
    }

    private sealed class NoOpDisposable : IDisposable
    {
        public static readonly NoOpDisposable Instance = new();
        public void Dispose() { }
    }

    private sealed class FakeSimulatorMqttClient : IMqttClient
    {
        private readonly bool _failFirstConnect;
        private int _connectCalls;
        private int _publishCalls;
        private volatile bool _isConnected;

        public FakeSimulatorMqttClient(bool failFirstConnect = false) => _failFirstConnect = failFirstConnect;

        public int ConnectCalls => Volatile.Read(ref _connectCalls);
        public int PublishCalls => Volatile.Read(ref _publishCalls);
        public bool IsConnected => _isConnected;
        public MqttClientOptions? Options { get; private set; }

        public event Func<MqttApplicationMessageReceivedEventArgs, Task>? ApplicationMessageReceivedAsync;
        public event Func<MqttClientConnectedEventArgs, Task>? ConnectedAsync;
        public event Func<MqttClientConnectingEventArgs, Task>? ConnectingAsync;
        public event Func<MqttClientDisconnectedEventArgs, Task>? DisconnectedAsync;
        public event Func<InspectMqttPacketEventArgs, Task>? InspectPacketAsync;

        public Task<MqttClientConnectResult> ConnectAsync(MqttClientOptions options, CancellationToken cancellationToken = default)
        {
            var attempt = Interlocked.Increment(ref _connectCalls);
            Options = options;
            if (_failFirstConnect && attempt == 1)
            {
                throw new InvalidOperationException("Simulated transient broker refusal");
            }

            _isConnected = true;
            return Task.FromResult(new MqttClientConnectResult());
        }

        public Task DisconnectAsync(MqttClientDisconnectOptions options, CancellationToken cancellationToken = default)
        {
            _isConnected = false;
            return Task.CompletedTask;
        }

        public Task<MqttClientPublishResult> PublishAsync(MqttApplicationMessage applicationMessage, CancellationToken cancellationToken = default)
        {
            Interlocked.Increment(ref _publishCalls);
            return Task.FromResult(new MqttClientPublishResult(1, MqttClientPublishReasonCode.Success, string.Empty, new List<MQTTnet.Packets.MqttUserProperty>()));
        }

        public Task<MqttClientSubscribeResult> SubscribeAsync(MqttClientSubscribeOptions options, CancellationToken cancellationToken = default)
        {
            var items = options.TopicFilters
                .Select(f => new MqttClientSubscribeResultItem(f, MqttClientSubscribeResultCode.GrantedQoS1))
                .ToList();
            return Task.FromResult(new MqttClientSubscribeResult(1, items, string.Empty, new List<MQTTnet.Packets.MqttUserProperty>()));
        }

        public Task<MqttClientUnsubscribeResult> UnsubscribeAsync(MqttClientUnsubscribeOptions options, CancellationToken cancellationToken = default)
            => Task.FromResult(new MqttClientUnsubscribeResult(1, new List<MqttClientUnsubscribeResultItem>(), string.Empty, new List<MQTTnet.Packets.MqttUserProperty>()));

        public Task PingAsync(CancellationToken cancellationToken = default) => Task.CompletedTask;

        public Task SendEnhancedAuthenticationExchangeDataAsync(MqttEnhancedAuthenticationExchangeData data, CancellationToken cancellationToken = default)
            => Task.CompletedTask;

        public void Dispose()
        {
            _ = ApplicationMessageReceivedAsync;
            _ = ConnectedAsync;
            _ = ConnectingAsync;
            _ = DisconnectedAsync;
            _ = InspectPacketAsync;
        }
    }
}
