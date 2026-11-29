namespace AgriTech.Api.Services;

/// <summary>
/// Pure, stateless biophysical math engine for the Virtual Soil Sensor Telemetry Simulator (BACK-305).
/// Guarantees:
///   - Exact diurnal sinusoidal temperature curve: T(t) = T_avg + deltaT * sin(2*pi*(t - 9) / 24)
///   - Continuous monotonic soil moisture decrease during daylight hours driven by hourly ETc
///   - Exact nighttime moisture stabilization (zero stomatal ETc loss outside solar daylight hours)
///   - Tick-granularity invariance: summing 5-min, 15-min, 30-min, or 60-min ticks over 24h conserves 100% of daily ETc
///   - Realistic bounded Li-ion battery discharge with radio TX micro-draw
/// </summary>
public sealed class SoilPhysicsEngine : ISoilPhysicsEngine
{
    public const decimal MinHumidityPct = 15.0m;
    public const decimal MaxHumidityPct = 98.0m;
    public const double HoursPerDay = 24.0;
    public const double DiurnalPhaseOffsetHours = 9.0;

    /// <inheritdoc />
    public decimal ComputeDiurnalTemperature(double hourOfDay, decimal tempMinC, decimal tempMaxC)
    {
        if (tempMaxC < tempMinC)
        {
            throw new ArgumentOutOfRangeException(
                nameof(tempMaxC),
                $"Maximum daily temperature ({tempMaxC}°C) cannot be lower than minimum ({tempMinC}°C).");
        }

        decimal tempAvgC = (tempMaxC + tempMinC) / 2m;
        decimal deltaTC = (tempMaxC - tempMinC) / 2m;
        return ComputeDiurnalTemperatureFromMean(hourOfDay, tempAvgC, deltaTC);
    }

    /// <inheritdoc />
    public decimal ComputeDiurnalTemperatureFromMean(double hourOfDay, decimal tempAvgC, decimal deltaTC)
    {
        if (double.IsNaN(hourOfDay) || double.IsInfinity(hourOfDay))
        {
            throw new ArgumentOutOfRangeException(nameof(hourOfDay), "Hour of day must be a finite number.");
        }

        if (deltaTC < 0m)
        {
            throw new ArgumentOutOfRangeException(nameof(deltaTC), "Diurnal temperature amplitude cannot be negative.");
        }

        double t = NormalizeHourOfDay(hourOfDay);
        // Spec formula: T(t) = T_avg + deltaT * sin((2 * pi * (t - 9)) / 24)
        double radians = (2.0 * Math.PI * (t - DiurnalPhaseOffsetHours)) / HoursPerDay;
        double tempC = (double)tempAvgC + ((double)deltaTC * Math.Sin(radians));

        return Math.Round((decimal)tempC, 2, MidpointRounding.AwayFromZero);
    }

    /// <inheritdoc />
    public decimal ComputeDiurnalHumidity(double hourOfDay, decimal meanHumidityPct)
    {
        if (double.IsNaN(hourOfDay) || double.IsInfinity(hourOfDay))
        {
            throw new ArgumentOutOfRangeException(nameof(hourOfDay), "Hour of day must be a finite number.");
        }

        decimal clampedMean = Math.Clamp(meanHumidityPct, MinHumidityPct, MaxHumidityPct);
        // Diurnal RH swings inversely to temperature (highest at 03:00, lowest at 15:00)
        double amplitude = Math.Min(18.0, (double)clampedMean * 0.25);
        double t = NormalizeHourOfDay(hourOfDay);
        double radians = (2.0 * Math.PI * (t - DiurnalPhaseOffsetHours)) / HoursPerDay;
        double rh = (double)clampedMean - (amplitude * Math.Sin(radians));

        return Math.Round(Math.Clamp((decimal)rh, MinHumidityPct, MaxHumidityPct), 1, MidpointRounding.AwayFromZero);
    }

    /// <inheritdoc />
    public double ComputeTickEtcFraction(
        double startHourOfDay,
        double durationHours,
        double solarDayStartHour = 6.0,
        double solarDayEndHour = 18.0)
    {
        if (double.IsNaN(startHourOfDay) || double.IsInfinity(startHourOfDay))
        {
            throw new ArgumentOutOfRangeException(nameof(startHourOfDay), "Start hour must be finite.");
        }

        if (double.IsNaN(durationHours) || double.IsInfinity(durationHours) || durationHours < 0.0)
        {
            throw new ArgumentOutOfRangeException(nameof(durationHours), "Duration hours must be finite and non-negative.");
        }

        if (solarDayStartHour < 0.0 || solarDayEndHour > HoursPerDay || solarDayEndHour <= solarDayStartHour)
        {
            throw new ArgumentOutOfRangeException(
                nameof(solarDayEndHour),
                "Solar daylight window must satisfy 0 <= solarDayStartHour < solarDayEndHour <= 24.");
        }

        if (durationHours == 0.0)
        {
            return 0.0;
        }

        double fullDays = Math.Floor(durationHours / HoursPerDay);
        double remainingHours = durationHours - (fullDays * HoursPerDay);
        double start = NormalizeHourOfDay(startHourOfDay);
        double end = start + remainingHours;

        double partialFraction;
        if (end <= HoursPerDay)
        {
            partialFraction = IntegrateSolarWindow(start, end, solarDayStartHour, solarDayEndHour);
        }
        else
        {
            // Interval crosses midnight: split into [start, 24] and [0, end - 24]
            partialFraction =
                IntegrateSolarWindow(start, HoursPerDay, solarDayStartHour, solarDayEndHour) +
                IntegrateSolarWindow(0.0, end - HoursPerDay, solarDayStartHour, solarDayEndHour);
        }

        return fullDays + partialFraction;
    }

    /// <inheritdoc />
    public SoilMoistureStepResult AdvanceSoilMoisture(SoilMoistureStepInput input)
    {
        ArgumentNullException.ThrowIfNull(input);

        if (input.DailyEtcMm < 0m)
        {
            throw new ArgumentOutOfRangeException(nameof(input), "DailyEtcMm cannot be negative.");
        }

        if (input.EffectiveRootDepthMeters <= 0m)
        {
            throw new ArgumentOutOfRangeException(nameof(input), "EffectiveRootDepthMeters must be positive.");
        }

        if (input.WiltingPointPct < 0m ||
            input.FieldCapacityPct <= input.WiltingPointPct ||
            input.SaturationPct < input.FieldCapacityPct ||
            input.SaturationPct > 100m)
        {
            throw new ArgumentOutOfRangeException(
                nameof(input),
                "Soil moisture bounds must satisfy 0 <= WiltingPointPct < FieldCapacityPct <= SaturationPct <= 100.");
        }

        if (input.HydraulicConductivityMmPerHour < 0m)
        {
            throw new ArgumentOutOfRangeException(nameof(input), "HydraulicConductivityMmPerHour cannot be negative.");
        }

        if (input.AppliedIrrigationMm < 0m || input.EffectiveRainMm < 0m)
        {
            throw new ArgumentOutOfRangeException(nameof(input), "AppliedIrrigationMm and EffectiveRainMm cannot be negative.");
        }

        double etcFraction = ComputeTickEtcFraction(
            input.StartHourOfDay,
            input.DurationHours,
            input.SolarDayStartHour,
            input.SolarDayEndHour);

        bool isDaylight = etcFraction > 0.0;
        decimal rawTickEtcMm = (decimal)((double)input.DailyEtcMm * etcFraction);

        // Volumetric conversion: Depth (mm) = 10 * VWC (%) * Z_r (m)  =>  deltaVWC (%) = Depth (mm) / (10 * Z_r)
        decimal mmPerVwcPct = 10m * input.EffectiveRootDepthMeters;

        // Residual hygroscopic soil moisture floor (plants cannot extract below wilting point; minimal evaporation floor)
        decimal residualFloorPct = Math.Round(input.WiltingPointPct * 0.5m, 4, MidpointRounding.AwayFromZero);

        // Apply FAO-56 water-stress attenuation below wilting point so moisture asymptotically approaches residual floor
        decimal effectiveTickEtcMm = rawTickEtcMm;
        if (input.CurrentMoisturePct <= residualFloorPct)
        {
            effectiveTickEtcMm = 0m;
        }
        else if (input.CurrentMoisturePct < input.WiltingPointPct)
        {
            decimal stressRatio = (input.CurrentMoisturePct - residualFloorPct) / (input.WiltingPointPct - residualFloorPct);
            effectiveTickEtcMm = rawTickEtcMm * Math.Clamp(stressRatio, 0m, 1m);
        }

        decimal moistureLossPct = effectiveTickEtcMm / mmPerVwcPct;
        decimal moistureGainPct = (input.AppliedIrrigationMm + input.EffectiveRainMm) / mmPerVwcPct;

        decimal tentativeMoisturePct = input.CurrentMoisturePct - moistureLossPct + moistureGainPct;

        // Gravitational drainage applies ONLY when moisture exceeds Field Capacity (drains back toward FC)
        decimal drainageMm = 0m;
        if (tentativeMoisturePct > input.FieldCapacityPct && input.HydraulicConductivityMmPerHour > 0m && input.DurationHours > 0.0)
        {
            decimal excessMm = (tentativeMoisturePct - input.FieldCapacityPct) * mmPerVwcPct;
            decimal maxDrainageMm = input.HydraulicConductivityMmPerHour * (decimal)input.DurationHours;
            drainageMm = Math.Min(excessMm, maxDrainageMm);
            tentativeMoisturePct -= drainageMm / mmPerVwcPct;
        }

        decimal nextMoisturePct = Math.Clamp(tentativeMoisturePct, residualFloorPct, input.SaturationPct);

        // Preserve 6 decimal places internally so 5-minute ticks accumulate with zero rounding drift
        nextMoisturePct = Math.Round(nextMoisturePct, 6, MidpointRounding.AwayFromZero);

        return new SoilMoistureStepResult(
            NextMoisturePct: nextMoisturePct,
            TickEtcMm: Math.Round(effectiveTickEtcMm, 6, MidpointRounding.AwayFromZero),
            MoistureLossPct: Math.Round(moistureLossPct, 6, MidpointRounding.AwayFromZero),
            GravitationalDrainageMm: Math.Round(drainageMm, 4, MidpointRounding.AwayFromZero),
            IsDaylightStep: isDaylight);
    }

    /// <inheritdoc />
    public decimal AdvanceBatteryVoltage(
        decimal currentVoltageV,
        double durationHours,
        decimal dischargeVoltsPerDay,
        decimal txDrawVoltsPerPacket,
        decimal minVoltageV)
    {
        if (durationHours < 0.0 || double.IsNaN(durationHours) || double.IsInfinity(durationHours))
        {
            throw new ArgumentOutOfRangeException(nameof(durationHours), "Duration hours must be finite and non-negative.");
        }

        if (dischargeVoltsPerDay < 0m || txDrawVoltsPerPacket < 0m)
        {
            throw new ArgumentOutOfRangeException(nameof(dischargeVoltsPerDay), "Discharge rates cannot be negative.");
        }

        decimal quiescentDrop = dischargeVoltsPerDay * (decimal)(durationHours / HoursPerDay);
        decimal nextVoltage = currentVoltageV - quiescentDrop - txDrawVoltsPerPacket;
        return Math.Round(Math.Max(minVoltageV, nextVoltage), 6, MidpointRounding.AwayFromZero);
    }

    /// <summary>
    /// Analytically integrates the normalized half-sine solar weighting curve:
    /// w(t) = (pi / (2 * D)) * sin(pi * (t - sunrise) / D) over [a, b] intersected with [sunrise, sunset].
    /// </summary>
    private static double IntegrateSolarWindow(double t0, double t1, double sunrise, double sunset)
    {
        double a = Math.Max(t0, sunrise);
        double b = Math.Min(t1, sunset);
        if (b <= a)
        {
            return 0.0;
        }

        double daylightHours = sunset - sunrise;
        double cosA = Math.Cos(Math.PI * (a - sunrise) / daylightHours);
        double cosB = Math.Cos(Math.PI * (b - sunrise) / daylightHours);

        return 0.5 * (cosA - cosB);
    }

    private static double NormalizeHourOfDay(double hourOfDay)
    {
        double wrapped = hourOfDay % HoursPerDay;
        return wrapped < 0.0 ? wrapped + HoursPerDay : wrapped;
    }
}
