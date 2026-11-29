namespace AgriTech.Api.Services;

/// <summary>
/// Input snapshot for advancing a parcel's simulated volumetric soil moisture over one simulation tick.
/// All moisture parameters are expressed in volumetric percentage points (e.g., 32.0 for 32% VWC).
/// </summary>
public sealed record SoilMoistureStepInput(
    decimal CurrentMoisturePct,
    decimal DailyEtcMm,
    double StartHourOfDay,
    double DurationHours,
    decimal EffectiveRootDepthMeters,
    decimal FieldCapacityPct,
    decimal WiltingPointPct,
    decimal SaturationPct,
    decimal HydraulicConductivityMmPerHour,
    double SolarDayStartHour = 6.0,
    double SolarDayEndHour = 18.0,
    decimal AppliedIrrigationMm = 0m,
    decimal EffectiveRainMm = 0m);

/// <summary>
/// Result of a single soil moisture simulation step.
/// </summary>
public sealed record SoilMoistureStepResult(
    decimal NextMoisturePct,
    decimal TickEtcMm,
    decimal MoistureLossPct,
    decimal GravitationalDrainageMm,
    bool IsDaylightStep);

/// <summary>
/// Deterministic biophysical engine powering the Virtual Soil Sensor Telemetry Simulator (BACK-305).
/// Models diurnal sinusoidal temperature/humidity cycles, solar-weighted FAO-56 ETc moisture decay,
/// gravitational drainage above Field Capacity, and Li-ion sensor node battery discharge.
/// </summary>
public interface ISoilPhysicsEngine
{
    /// <summary>
    /// Computes diurnal temperature (°C) using the exact Phase 3 sinusoidal model:
    /// T(t) = T_avg + deltaT * sin(2 * pi * (t - 9) / 24)
    /// where T_avg = (tempMinC + tempMaxC) / 2 and deltaT = (tempMaxC - tempMinC) / 2.
    /// </summary>
    decimal ComputeDiurnalTemperature(double hourOfDay, decimal tempMinC, decimal tempMaxC);

    /// <summary>
    /// Computes diurnal temperature (°C) directly from daily mean (T_avg) and diurnal amplitude (deltaT):
    /// T(t) = T_avg + deltaT * sin(2 * pi * (t - 9) / 24).
    /// </summary>
    decimal ComputeDiurnalTemperatureFromMean(double hourOfDay, decimal tempAvgC, decimal deltaTC);

    /// <summary>
    /// Computes diurnal ambient relative humidity (%) in inverse phase to daytime heating,
    /// peaking near pre-dawn (03:00) and reaching its trough near mid-afternoon (15:00).
    /// </summary>
    decimal ComputeDiurnalHumidity(double hourOfDay, decimal meanHumidityPct);

    /// <summary>
    /// Computes the exact analytical fraction [0..1+] of daily ETc occurring during [startHourOfDay, startHourOfDay + durationHours].
    /// Uses a normalized half-sine solar profile during daylight (sunrise..sunset) and exactly 0 during nighttime,
    /// ensuring the sum over any 24-hour tick granularity (5–60 min) equals exactly 1.0.
    /// </summary>
    double ComputeTickEtcFraction(
        double startHourOfDay,
        double durationHours,
        double solarDayStartHour = 6.0,
        double solarDayEndHour = 18.0);

    /// <summary>
    /// Advances a parcel's volumetric soil moisture percentage (VWC %) over a single simulation tick
    /// using hourly/sub-hourly FAO-56 ETc decay, optional rain/irrigation additions, and gravitational drainage.
    /// </summary>
    SoilMoistureStepResult AdvanceSoilMoisture(SoilMoistureStepInput input);

    /// <summary>
    /// Computes the next battery voltage (V) after elapsed simulation time and one MQTT packet transmission.
    /// </summary>
    decimal AdvanceBatteryVoltage(
        decimal currentVoltageV,
        double durationHours,
        decimal dischargeVoltsPerDay,
        decimal txDrawVoltsPerPacket,
        decimal minVoltageV);
}
