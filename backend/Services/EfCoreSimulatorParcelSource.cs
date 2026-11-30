using AgriTech.Api.Configuration;
using AgriTech.Api.Data;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;

namespace AgriTech.Api.Services;

/// <summary>
/// EF Core implementation of ISimulatorParcelSource using short-lived DI scopes, AsNoTracking() queries,
/// date-bounded weather_cache lookups, and new-parcel-only sensor_telemetry initialization so database
/// memory and I/O remain strictly bounded across multi-day simulation loops (BACK-305).
/// </summary>
public sealed class EfCoreSimulatorParcelSource : ISimulatorParcelSource
{
    public const int WeatherFallbackWindowDays = 14;

    private readonly IServiceScopeFactory _scopeFactory;
    private readonly SoilSimulatorOptions _options;

    public EfCoreSimulatorParcelSource(
        IServiceScopeFactory scopeFactory,
        IOptions<SoilSimulatorOptions> options)
    {
        _scopeFactory = scopeFactory ?? throw new ArgumentNullException(nameof(scopeFactory));
        _options = options?.Value ?? throw new ArgumentNullException(nameof(options));
    }

    /// <inheritdoc />
    public async Task<IReadOnlyList<SimulatedParcelContext>> LoadActiveParcelsAsync(
        DateOnly simulatedDate,
        IReadOnlySet<Guid>? alreadyInitializedParcelIds = null,
        CancellationToken cancellationToken = default)
    {
        using var scope = _scopeFactory.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AgriTechDbContext>();

        var parcels = await db.Parcels
            .AsNoTracking()
            .Select(p => new
            {
                p.Id,
                p.Name,
                p.PlantingDate,
                p.KcCurrent,
                p.AreaHectares,
                p.IrrigationEfficiency,
                CropName = p.Crop.CommonName,
                CropMaxRootDepthM = (decimal?)p.Crop.DefaultRootDepthMaxM,
                FieldCapacityRaw = p.SoilProfile.FieldCapacityPct,
                WiltingPointRaw = p.SoilProfile.WiltingPointPct,
                SaturationRaw = p.SoilProfile.SaturationPct,
                HydraulicConductivity = p.SoilProfile.HydraulicConductivity,
                ActiveNodeUid = p.SensorNodes
                    .Where(n => n.Status == "ACTIVE")
                    .OrderBy(n => n.InstalledAt)
                    .Select(n => n.HardwareUid)
                    .FirstOrDefault()
            })
            .ToListAsync(cancellationToken);

        if (parcels.Count == 0)
        {
            return Array.Empty<SimulatedParcelContext>();
        }

        var parcelIds = parcels.Select(p => p.Id).ToList();

        // 1. Primary indexed lookup for exact simulatedDate (uses unique index uq_weather_parcel_date)
        var exactWeatherRows = await db.WeatherCaches
            .AsNoTracking()
            .Where(w => w.ForecastDate == simulatedDate && parcelIds.Contains(w.ParcelId))
            .Select(w => new WeatherSnapshot(
                w.ParcelId,
                w.ForecastDate,
                w.Et0Mm,
                w.EffectivePrecipitationMm,
                w.TempMinC,
                w.TempMaxC,
                w.RelativeHumidityAvgPct))
            .ToListAsync(cancellationToken);

        var weatherByParcel = exactWeatherRows.ToDictionary(w => w.ParcelId);

        // 2. Bounded fallback window (+/- 14 days) ONLY for parcels lacking an exact simulatedDate row
        var missingWeatherParcelIds = parcelIds.Where(id => !weatherByParcel.ContainsKey(id)).ToList();
        if (missingWeatherParcelIds.Count > 0)
        {
            var windowStart = simulatedDate.AddDays(-WeatherFallbackWindowDays);
            var windowEnd = simulatedDate.AddDays(WeatherFallbackWindowDays);

            var nearbyWeatherRows = await db.WeatherCaches
                .AsNoTracking()
                .Where(w =>
                    missingWeatherParcelIds.Contains(w.ParcelId) &&
                    w.ForecastDate >= windowStart &&
                    w.ForecastDate <= windowEnd)
                .Select(w => new WeatherSnapshot(
                    w.ParcelId,
                    w.ForecastDate,
                    w.Et0Mm,
                    w.EffectivePrecipitationMm,
                    w.TempMinC,
                    w.TempMaxC,
                    w.RelativeHumidityAvgPct))
                .ToListAsync(cancellationToken);

            foreach (var group in nearbyWeatherRows.GroupBy(w => w.ParcelId))
            {
                weatherByParcel[group.Key] = group
                    .OrderBy(w => Math.Abs(w.ForecastDate.DayNumber - simulatedDate.DayNumber))
                    .First();
            }
        }

        // 3. Query latest sensor_telemetry ONLY for newly discovered (not yet initialized) parcels
        var uninitializedParcelIds = alreadyInitializedParcelIds is null || alreadyInitializedParcelIds.Count == 0
            ? parcelIds
            : parcelIds.Where(id => !alreadyInitializedParcelIds.Contains(id)).ToList();

        Dictionary<Guid, decimal?> latestTelemetry;
        if (uninitializedParcelIds.Count > 0)
        {
            latestTelemetry = await db.SensorTelemetries
                .AsNoTracking()
                .Where(t => uninitializedParcelIds.Contains(t.ParcelId))
                .GroupBy(t => t.ParcelId)
                .Select(g => new
                {
                    ParcelId = g.Key,
                    SoilMoisturePct = g.OrderByDescending(t => t.Timestamp).Select(t => t.SoilMoisturePct).FirstOrDefault()
                })
                .ToDictionaryAsync(x => x.ParcelId, x => (decimal?)x.SoilMoisturePct, cancellationToken);
        }
        else
        {
            latestTelemetry = new Dictionary<Guid, decimal?>();
        }

        var results = new List<SimulatedParcelContext>(parcels.Count);
        foreach (var p in parcels)
        {
            var (fcPct, wpPct, satPct) = NormalizeSoilBounds(
                p.FieldCapacityRaw,
                p.WiltingPointRaw,
                p.SaturationRaw);

            weatherByParcel.TryGetValue(p.Id, out var weather);
            latestTelemetry.TryGetValue(p.Id, out var lastMoisture);

            decimal tempMin = weather?.TempMinC ?? _options.DefaultTempMinC;
            decimal tempMax = weather?.TempMaxC ?? _options.DefaultTempMaxC;
            if (tempMax < tempMin)
            {
                (tempMin, tempMax) = (tempMax, tempMin);
            }

            string nodeId = !string.IsNullOrWhiteSpace(p.ActiveNodeUid)
                ? p.ActiveNodeUid
                : BuildDeterministicVirtualNodeId(p.Id);

            results.Add(new SimulatedParcelContext(
                ParcelId: p.Id,
                ParcelName: p.Name,
                NodeId: nodeId,
                CropName: p.CropName,
                PlantingDate: p.PlantingDate,
                CropMaxRootDepthM: p.CropMaxRootDepthM,
                FallbackKc: p.KcCurrent > 0m ? p.KcCurrent : 0.60m,
                FieldCapacityPct: fcPct,
                WiltingPointPct: wpPct,
                SaturationPct: satPct,
                HydraulicConductivityMmPerHour: Math.Max(0m, p.HydraulicConductivity),
                DailyEt0Mm: weather is not null && weather.Et0Mm >= 0m ? weather.Et0Mm : _options.DefaultDailyEt0Mm,
                DailyEffectiveRainMm: weather is not null && weather.EffectivePrecipitationMm >= 0m ? weather.EffectivePrecipitationMm : 0m,
                TempMinC: tempMin,
                TempMaxC: tempMax,
                MeanAmbientHumidityPct: weather?.RelativeHumidityAvgPct ?? _options.DefaultAmbientHumidityPct,
                LastObservedMoisturePct: lastMoisture,
                AreaHectares: p.AreaHectares > 0m ? p.AreaHectares : 1.0m,
                IrrigationEfficiency: p.IrrigationEfficiency > 0m ? p.IrrigationEfficiency : 0.88m));
        }

        return results;
    }

    internal static string BuildDeterministicVirtualNodeId(Guid parcelId)
        => $"sim-node-{parcelId.ToString("N")[..8]}-01";

    internal static decimal NormalizeToPercent(decimal rawValue, decimal fallbackPct)
    {
        if (rawValue <= 0m)
        {
            return fallbackPct;
        }

        // soil_profiles stores fractions (e.g. 0.320); rescale <= 1.0 to volumetric percentage (32.0)
        decimal scaled = rawValue <= 1.0m ? rawValue * 100m : rawValue;
        return Math.Clamp(scaled, 0m, 100m);
    }

    /// <summary>
    /// Normalizes raw database soil hydraulic constants into strictly ordered physical volumetric percentages:
    /// 0 &lt;= WiltingPointPct &lt; FieldCapacityPct &lt;= SaturationPct &lt;= 100.
    /// </summary>
    internal static (decimal FieldCapacityPct, decimal WiltingPointPct, decimal SaturationPct) NormalizeSoilBounds(
        decimal rawFieldCapacity,
        decimal rawWiltingPoint,
        decimal rawSaturation)
    {
        decimal fcPct = Math.Clamp(NormalizeToPercent(rawFieldCapacity, 32.0m), 2.0m, 99.0m);
        decimal wpPct = NormalizeToPercent(rawWiltingPoint, 12.0m);
        if (wpPct < 0m || wpPct >= fcPct)
        {
            wpPct = Math.Round(fcPct * 0.40m, 2, MidpointRounding.AwayFromZero);
        }

        decimal satPct = NormalizeToPercent(rawSaturation, 45.0m);
        if (satPct < fcPct)
        {
            satPct = Math.Min(100.0m, fcPct + 10.0m);
        }

        return (fcPct, wpPct, Math.Clamp(satPct, fcPct, 100.0m));
    }

    private sealed record WeatherSnapshot(
        Guid ParcelId,
        DateOnly ForecastDate,
        decimal Et0Mm,
        decimal EffectivePrecipitationMm,
        decimal TempMinC,
        decimal TempMaxC,
        decimal? RelativeHumidityAvgPct);
}
