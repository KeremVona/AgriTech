using System.Text.Json.Serialization;

namespace AgriTech.Api.Models.DTOs;

/// <summary>
/// Live valve actuator physical/operational state serialized as exact UPPERCASE strings
/// per irrigation-api-contract.md §3.
/// </summary>
[JsonConverter(typeof(JsonStringEnumConverter<ValveState>))]
public enum ValveState
{
    [JsonStringEnumMemberName("CLOSED")]
    Closed,

    [JsonStringEnumMemberName("OPENING")]
    Opening,

    [JsonStringEnumMemberName("PUMPING")]
    Pumping,

    [JsonStringEnumMemberName("STOPPING")]
    Stopping
}

/// <summary>
/// Exact response shape for GET /api/v1/parcels/{parcelId}/irrigation/status (irrigation-api-contract.md §3).
/// </summary>
public sealed class IrrigationStatusDto
{
    public ValveState ValveState { get; init; } = ValveState.Closed;
    public decimal FlowRateLpm { get; init; }
    public IrrigationEventDto? ActiveEvent { get; init; }
    public IrrigationEventDto? NextScheduledEvent { get; init; }
    public IrrigationEventDto? LastEvent { get; init; }
    public DateTime ServerTime { get; init; } = DateTime.UtcNow;
}

/// <summary>
/// Request payload for POST /api/v1/parcels/{parcelId}/irrigate-manual (irrigation-api-contract.md §4).
/// Allowed durations: 15, 30, 45, or 60 minutes.
/// </summary>
public sealed class ManualIrrigationRequestDto
{
    public int DurationMinutes { get; init; }
}

/// <summary>
/// Soil capacity bounds embedded in GET /api/v1/parcels/{parcelId}/telemetry (irrigation-api-contract.md §2).
/// Moisture capacities are in percent (e.g., 32.0); madFraction stays a fraction (e.g., 0.50).
/// </summary>
public sealed class SoilBoundsContractDto
{
    public decimal FieldCapacityPct { get; init; }
    public decimal WiltingPointPct { get; init; }
    public decimal SaturationPct { get; init; }
    public decimal MadFraction { get; init; }
}

/// <summary>
/// Single chronological time-series point returned by GET /api/v1/parcels/{parcelId}/telemetry (irrigation-api-contract.md §2).
/// </summary>
public sealed class TelemetryChartPointDto
{
    public DateTime Timestamp { get; init; }
    public decimal? SoilMoisturePct { get; init; }
    public decimal? EtcMm { get; init; }
    public decimal EffectiveRainMm { get; init; }
    public decimal IrrigationMm { get; init; }
    public bool IsForecast { get; init; }
}

/// <summary>
/// Exact response shape for GET /api/v1/parcels/{parcelId}/telemetry?window=24h|7d|30d (irrigation-api-contract.md §2).
/// </summary>
public sealed class ParcelTelemetrySeriesDto
{
    public Guid ParcelId { get; init; }
    public string Window { get; init; } = "7d";
    public string Resolution { get; init; } = "day";
    public SoilBoundsContractDto? Soil { get; init; }
    public IReadOnlyList<TelemetryChartPointDto> Points { get; init; } = Array.Empty<TelemetryChartPointDto>();
    public IReadOnlyList<IrrigationEventDto> IrrigationEvents { get; init; } = Array.Empty<IrrigationEventDto>();
}

/// <summary>
/// Outcome of a single ValveActuatorWorker lifecycle transition cycle.
/// </summary>
public sealed record ValveCycleSummaryDto(
    int EventsOpened,
    int EventsCompleted,
    int MqttDispatchFailures);
