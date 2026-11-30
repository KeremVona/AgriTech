using AgriTech.Api.Configuration;
using AgriTech.Api.Data;
using AgriTech.Api.Extensions;
using AgriTech.Api.Services;
using Microsoft.EntityFrameworkCore;

var builder = WebApplication.CreateBuilder(args);

// Add services to the container.
// Configure ASP.NET Core Controllers with NetTopologySuite GeoJSON serialization (RFC 7946, SRID 4326)
builder.Services.AddControllers()
    .AddGeoJsonSerialization(srid: GeoJsonSerializationExtensions.DefaultSpatialReferenceId);

// Learn more about configuring OpenAPI at https://aka.ms/aspnet/openapi
builder.Services.AddOpenApi();

builder.Services.AddCors(options =>
{
    options.AddPolicy("AllowLocalhost", policy =>
    {
        policy.WithOrigins("http://localhost:5173", "http://localhost:3000")
              .AllowAnyHeader()
              .AllowAnyMethod();
    });
});

// DbContext (PostgreSQL + NetTopologySuite spatial provider)
builder.Services.AddDbContext<AgriTechDbContext>(options => 
{
    options.UseNpgsql(
        builder.Configuration.GetConnectionString("DefaultConnection"),
        npgsqlOptions => npgsqlOptions.UseNetTopologySuite());
    options.ConfigureWarnings(w => 
        w.Ignore(Microsoft.EntityFrameworkCore.Diagnostics.RelationalEventId.PendingModelChangesWarning));
});

// BACK-301: Open-Meteo Weather Client with Polly Resilience Policy (Rate limiting 429, retry with backoff & jitter)
builder.Services.AddOpenMeteoClientWithResilience(builder.Configuration);

// BACK-301: Weather Ingestion Service & Scheduled Background Job
builder.Services.AddScoped<IWeatherIngestionService, WeatherIngestionService>();
builder.Services.Configure<WeatherIngestionOptions>(
    builder.Configuration.GetSection(WeatherIngestionOptions.SectionName));
builder.Services.AddHostedService<WeatherIngestionBackgroundService>();

// BACK-302: FAO-56 Dynamic Crop Coefficient (Kc) & Phenology Engine
builder.Services.Configure<CropPhenologyOptions>(
    builder.Configuration.GetSection(CropPhenologyOptions.SectionName));
builder.Services.AddSingleton<ICropPhenologyService, CropPhenologyService>();
builder.Services.AddScoped<IParcelPhenologyQueryService, ParcelPhenologyQueryService>();

// BACK-303: Root-Zone Water Deficit & Actuation Trigger Engine
builder.Services.AddScoped<IIrrigationSchedulingEngine, IrrigationSchedulingEngine>();

// BACK-304: Eclipse Mosquitto MQTT Client with Persistent Wildcard Subscription & Auto-Reconnect
builder.Services.AddOptions<MqttOptions>()
    .Bind(builder.Configuration.GetSection(MqttOptions.SectionName))
    .Validate(opts =>
        !opts.Enabled ||
        (!string.IsNullOrWhiteSpace(opts.Host) &&
         opts.Port is >= 1 and <= 65535 &&
         !string.IsNullOrWhiteSpace(opts.ClientId) &&
         !string.IsNullOrWhiteSpace(opts.TelemetryWildcardTopic) &&
         opts.ReconnectInitialDelaySeconds >= 1 &&
         opts.ReconnectMaxDelaySeconds >= opts.ReconnectInitialDelaySeconds),
        "Invalid MqttOptions configuration: verify Host, Port (1-65535), ClientId, TelemetryWildcardTopic, and reconnect delay bounds.")
    .ValidateOnStart();
builder.Services.AddSingleton<MqttClientService>();
builder.Services.AddSingleton<IMqttClientService>(sp => sp.GetRequiredService<MqttClientService>());

// BACK-306: Register TelemetryIngestionWorker BEFORE MqttClientService & Simulator so handlers attach
// prior to persistent QoS 1 replay on startup and drain cleanly AFTER publishers stop on shutdown.
builder.Services.AddOptions<TelemetryIngestionOptions>()
    .Bind(builder.Configuration.GetSection(TelemetryIngestionOptions.SectionName))
    .Validate(opts =>
        opts.ChannelCapacity is >= 64 and <= 100_000 &&
        opts.MaxBatchSize is >= 1 and <= 512 &&
        opts.BatchFlushWindowMs is >= 0 and <= 1000 &&
        opts.ValvePollIntervalMs is >= 100 and <= 60_000 &&
        double.IsFinite(opts.ValveDurationAccelerationFactor) &&
        opts.ValveDurationAccelerationFactor is >= 0.01 and <= 3600.0 &&
        opts.MaxNodeCacheEntries is >= 64 and <= 100_000,
        "Invalid TelemetryIngestionOptions configuration: verify ChannelCapacity, MaxBatchSize, BatchFlushWindowMs, ValvePollIntervalMs, ValveDurationAccelerationFactor, and MaxNodeCacheEntries.")
    .ValidateOnStart();
builder.Services.AddSingleton<IValveActuationSignal, ValveActuationSignal>();
builder.Services.AddSingleton<ITelemetryBatchWriter, EfCoreTelemetryBatchWriter>();
builder.Services.AddScoped<IValveActuatorService, ValveActuatorService>();
builder.Services.AddSingleton<TelemetryIngestionWorker>();
builder.Services.AddSingleton<ITelemetryIngestionService>(sp => sp.GetRequiredService<TelemetryIngestionWorker>());
builder.Services.AddHostedService(sp => sp.GetRequiredService<TelemetryIngestionWorker>());
builder.Services.AddHostedService(sp => sp.GetRequiredService<MqttClientService>());
builder.Services.AddHostedService<ValveActuatorWorker>();

// BACK-305: Virtual Soil Sensor Telemetry Simulator (Diurnal Physics, Hourly ETc Decay & Mosquitto Publisher)
builder.Services.AddOptions<SoilSimulatorOptions>()
    .Bind(builder.Configuration.GetSection(SoilSimulatorOptions.SectionName))
    .Validate(opts =>
        !opts.Enabled ||
        (opts.SimulatedTickMinutes is >= SoilSimulatorOptions.MinSimulatedTickMinutes and <= SoilSimulatorOptions.MaxSimulatedTickMinutes &&
         opts.RealTickIntervalMs >= 50 &&
         opts.InitialDelaySeconds >= 0 &&
         opts.ParcelRefreshIntervalTicks >= 1 &&
         !string.IsNullOrWhiteSpace(opts.MqttHost) &&
         opts.MqttPort is >= 1 and <= 65535 &&
         !string.IsNullOrWhiteSpace(opts.ClientId) &&
         opts.ReconnectInitialDelaySeconds >= 1 &&
         opts.ReconnectMaxDelaySeconds >= opts.ReconnectInitialDelaySeconds &&
         opts.SolarDayStartHour >= 0.0 &&
         opts.SolarDayEndHour <= 24.0 &&
         opts.SolarDayEndHour > opts.SolarDayStartHour &&
         opts.DefaultTempMaxC >= opts.DefaultTempMinC &&
         opts.DefaultDailyEt0Mm >= 0m &&
         opts.DefaultRootDepthMeters > 0m &&
         opts.InitialAvailableWaterFraction is > 0m and <= 1.0m &&
         opts.InitialBatteryVoltage >= opts.MinBatteryVoltage &&
         opts.InitialBatteryVoltage <= 9.99m &&
         opts.MinBatteryVoltage > 0m &&
         opts.BatteryDischargeVoltsPerDay >= 0m &&
         opts.BatteryTxDrawVoltsPerPacket >= 0m),
        "Invalid SoilSimulatorOptions configuration: verify SimulatedTickMinutes (5-60), RealTickIntervalMs (>=50), reconnect bounds, MQTT settings, solar window, and battery thresholds.")
    .ValidateOnStart();
builder.Services.AddSingleton<ISoilPhysicsEngine, SoilPhysicsEngine>();
builder.Services.AddSingleton<ISimulatorParcelSource, EfCoreSimulatorParcelSource>();
builder.Services.AddSingleton<ISimulatorMqttPublisher, MosquittoTelemetryPublisher>();
builder.Services.AddSingleton<SoilTelemetrySimulatorWorker>();
builder.Services.AddSingleton<ISoilTelemetrySimulator>(sp => sp.GetRequiredService<SoilTelemetrySimulatorWorker>());
builder.Services.AddHostedService(sp => sp.GetRequiredService<SoilTelemetrySimulatorWorker>());

builder.Services.Configure<GeminiOptions>(builder.Configuration.GetSection(GeminiOptions.SectionName));
builder.Services.AddHttpClient<IGeminiAdvisoryClient, GeminiAdvisoryClient>(client =>
{
    client.Timeout = TimeSpan.FromSeconds(15);
});

var app = builder.Build();

// Configure the HTTP request pipeline.
if (app.Environment.IsDevelopment())
{
    app.MapOpenApi();

    // D2: Automatically apply pending EF Core migrations at backend start-up in Development
    using (var scope = app.Services.CreateScope())
    {
        var db = scope.ServiceProvider.GetRequiredService<AgriTechDbContext>();
        var logger = scope.ServiceProvider.GetRequiredService<ILogger<Program>>();
        logger.LogInformation("Applying EF Core migrations at start-up (Development environment)...");
        db.Database.Migrate();
        logger.LogInformation("EF Core migrations applied successfully.");

        // Finding 2: Seed development farm owner with fixed UUID in Development only (never in production)
        var devOwnerId = Guid.Parse("a0000000-0000-0000-0000-000000000001");
        if (!db.Users.Any(u => u.Id == devOwnerId))
        {
            logger.LogInformation("Seeding development owner user ({UserId})...", devOwnerId);
            db.Users.Add(new AgriTech.Api.Models.User
            {
                Id = devOwnerId,
                Email = "dev-owner@agritech.local",
                FullName = "Development Farm Owner",
                Role = "FARM_OWNER",
                PhoneNumber = "+905550000001",
                IsActive = true
            });
            db.SaveChanges();
            logger.LogInformation("Development owner user seeded successfully.");
        }
    }
}
// NOTE (Production Deployment): In Production environments, do NOT execute automatic runtime migrations.
// Instead, apply migrations out-of-band as an automated CI/CD deployment step:
// `dotnet ef database update --connection "<ProductionConnectionString>"`

// Global exception handling: translates NetTopologySuite geometry/deserialization exceptions to 400 Bad Request
app.Use(async (context, next) =>
{
    try
    {
        await next();
    }
    catch (Exception ex) when (ex is ArgumentException or NetTopologySuite.Geometries.TopologyException or System.Text.Json.JsonException)
    {
        if (!context.Response.HasStarted)
        {
            context.Response.StatusCode = StatusCodes.Status400BadRequest;
            context.Response.ContentType = "application/problem+json";
            var problem = new Microsoft.AspNetCore.Mvc.ProblemDetails
            {
                Status = StatusCodes.Status400BadRequest,
                Title = "Invalid geometry or request payload",
                Detail = ex.Message
            };
            await context.Response.WriteAsJsonAsync(problem);
        }
    }
});

app.UseCors("AllowLocalhost");

app.UseHttpsRedirection();

app.UseAuthorization();

app.MapControllers();

app.Run();
