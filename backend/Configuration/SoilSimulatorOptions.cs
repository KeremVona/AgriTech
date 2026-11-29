namespace AgriTech.Api.Configuration;

/// <summary>
/// Configuration options for the Virtual Soil Sensor Telemetry Simulator (BACK-305).
/// Connects to Eclipse Mosquitto using the least-privilege 'agritech_simulator' identity
/// and advances a virtual simulation clock by 5–60 simulated minutes per tick.
/// </summary>
public class SoilSimulatorOptions
{
    public const string SectionName = "SoilSimulator";

    public const int MinSimulatedTickMinutes = 5;
    public const int MaxSimulatedTickMinutes = 60;

    /// <summary>
    /// Enables or disables the background telemetry simulator worker. Default is true.
    /// </summary>
    public bool Enabled { get; set; } = true;

    /// <summary>
    /// Number of simulated minutes elapsed on each internal simulator clock tick (must be between 5 and 60).
    /// Default is 60 simulated minutes (1 simulated hour per tick).
    /// </summary>
    public int SimulatedTickMinutes { get; set; } = 60;

    /// <summary>
    /// Wall-clock interval in milliseconds between simulation ticks. Default is 5000 ms (5 seconds).
    /// </summary>
    public int RealTickIntervalMs { get; set; } = 5000;

    /// <summary>
    /// Delay in seconds before the simulator starts its first tick after host startup. Default is 5 seconds.
    /// </summary>
    public int InitialDelaySeconds { get; set; } = 5;

    /// <summary>
    /// Number of ticks between database refreshes of active parcels and daily weather_cache rows.
    /// Keeps database load minimal while pruning deleted parcels to prevent memory leaks.
    /// </summary>
    public int ParcelRefreshIntervalTicks { get; set; } = 12;

    // ── Dedicated Mosquitto Simulator Client Settings (least-privilege ACL) ───

    /// <summary>
    /// Mosquitto broker hostname ("mosquitto" inside Docker agritech_internal, "127.0.0.1" on local dev host).
    /// </summary>
    public string MqttHost { get; set; } = "127.0.0.1";

    /// <summary>
    /// Mosquitto broker TCP port. Default is 1883.
    /// </summary>
    public int MqttPort { get; set; } = 1883;

    /// <summary>
    /// MQTT client identifier for the virtual soil sensor simulator.
    /// </summary>
    public string ClientId { get; set; } = "agritech-soil-simulator";

    /// <summary>
    /// Authenticated Mosquitto username configured in acl.conf (default: agritech_simulator).
    /// </summary>
    public string Username { get; set; } = "agritech_simulator";

    /// <summary>
    /// Authenticated Mosquitto password (override via SoilSimulator__Password or User Secrets in production).
    /// </summary>
    public string Password { get; set; } = string.Empty;

    /// <summary>
    /// Enables TLS/SSL transport encryption when connecting to a TLS-enabled broker listener.
    /// </summary>
    public bool UseTls { get; set; } = false;

    /// <summary>
    /// MQTT connection attempt timeout in seconds. Default is 10 seconds.
    /// </summary>
    public int ConnectTimeoutSeconds { get; set; } = 10;

    /// <summary>
    /// MQTT keep-alive ping interval in seconds. Default is 30 seconds.
    /// </summary>
    public int KeepAliveSeconds { get; set; } = 30;

    /// <summary>
    /// Initial delay in seconds before retrying a failed broker connection. Default is 2 seconds.
    /// </summary>
    public int ReconnectInitialDelaySeconds { get; set; } = 2;

    /// <summary>
    /// Maximum backoff cap in seconds between broker connection retries. Default is 60 seconds.
    /// </summary>
    public int ReconnectMaxDelaySeconds { get; set; } = 60;

    // ── Physical & Meteorological Fallback Constants ──────────────────────────

    /// <summary>
    /// Fallback daily reference evapotranspiration ET0 (mm/day) when weather_cache has no record for the simulated date.
    /// </summary>
    public decimal DefaultDailyEt0Mm { get; set; } = 4.8m;

    /// <summary>
    /// Fallback daily minimum temperature (°C) for diurnal sinusoidal generation.
    /// </summary>
    public decimal DefaultTempMinC { get; set; } = 14.0m;

    /// <summary>
    /// Fallback daily maximum temperature (°C) for diurnal sinusoidal generation.
    /// </summary>
    public decimal DefaultTempMaxC { get; set; } = 28.0m;

    /// <summary>
    /// Fallback mean ambient relative humidity (%) when weather_cache has no humidity reading.
    /// </summary>
    public decimal DefaultAmbientHumidityPct { get; set; } = 55.0m;

    /// <summary>
    /// Fallback effective root depth Z_r (m) if crop phenology lookup cannot resolve a profile.
    /// </summary>
    public decimal DefaultRootDepthMeters { get; set; } = 0.60m;

    /// <summary>
    /// Fraction of Available Water (0..1) above wilting point used to initialize a parcel that has no prior telemetry.
    /// E.g., 0.90 initializes moisture at WP + 0.90 * (FC - WP).
    /// </summary>
    public decimal InitialAvailableWaterFraction { get; set; } = 0.90m;

    /// <summary>
    /// Starting Li-ion battery voltage (V) for a freshly initialized virtual sensor node.
    /// </summary>
    public decimal InitialBatteryVoltage { get; set; } = 4.15m;

    /// <summary>
    /// Cutoff minimum Li-ion battery voltage (V) preventing unrealistic negative or sub-cutoff drift.
    /// </summary>
    public decimal MinBatteryVoltage { get; set; } = 3.20m;

    /// <summary>
    /// Baseline quiescent battery voltage discharge rate per simulated 24-hour day (V/day).
    /// </summary>
    public decimal BatteryDischargeVoltsPerDay { get; set; } = 0.008m;

    /// <summary>
    /// Additional radio transmission micro-draw per published MQTT telemetry packet (V/packet).
    /// </summary>
    public decimal BatteryTxDrawVoltsPerPacket { get; set; } = 0.0001m;

    /// <summary>
    /// Local/simulated hour of sunrise when stomatal evapotranspiration begins (default: 6.0 = 06:00).
    /// </summary>
    public double SolarDayStartHour { get; set; } = 6.0;

    /// <summary>
    /// Local/simulated hour of sunset when stomatal evapotranspiration stops (default: 18.0 = 18:00).
    /// </summary>
    public double SolarDayEndHour { get; set; } = 18.0;
}
