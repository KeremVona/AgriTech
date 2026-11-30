namespace AgriTech.Api.Services;

/// <summary>
/// Read-only projection of a parcel's agronomic, soil hydraulic, sensor node, and meteorological context
/// needed for one virtual soil sensor simulation cycle (BACK-305).
/// </summary>
public sealed record SimulatedParcelContext(
    Guid ParcelId,
    string ParcelName,
    string NodeId,
    string CropName,
    DateOnly PlantingDate,
    decimal? CropMaxRootDepthM,
    decimal FallbackKc,
    decimal FieldCapacityPct,
    decimal WiltingPointPct,
    decimal SaturationPct,
    decimal HydraulicConductivityMmPerHour,
    decimal DailyEt0Mm,
    decimal DailyEffectiveRainMm,
    decimal TempMinC,
    decimal TempMaxC,
    decimal MeanAmbientHumidityPct,
    decimal? LastObservedMoisturePct,
    decimal AreaHectares = 1.0m,
    decimal IrrigationEfficiency = 0.88m);

/// <summary>
/// Abstraction that supplies active parcel simulation contexts to SoilTelemetrySimulatorWorker
/// without retaining EF Core change-tracker graphs across simulation ticks.
/// </summary>
public interface ISimulatorParcelSource
{
    /// <summary>
    /// Loads all active parcels along with their soil profiles, crop metadata, and daily meteorological inputs
    /// for the specified simulated UTC date.
    /// Pass <paramref name="alreadyInitializedParcelIds"/> to skip redundant historical sensor_telemetry lookups
    /// for parcels already tracked in memory.
    /// </summary>
    Task<IReadOnlyList<SimulatedParcelContext>> LoadActiveParcelsAsync(
        DateOnly simulatedDate,
        IReadOnlySet<Guid>? alreadyInitializedParcelIds = null,
        CancellationToken cancellationToken = default);
}
