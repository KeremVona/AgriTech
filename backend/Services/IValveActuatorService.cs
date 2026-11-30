using AgriTech.Api.Models.DTOs;

namespace AgriTech.Api.Services;

/// <summary>
/// Outcome status for manual valve actuation and abort operations.
/// </summary>
public enum ValveCommandOutcome
{
    Success,
    NotFound,
    Conflict,
    BadRequest,
    ServiceUnavailable
}

/// <summary>
/// Structured result returned by manual override and abort endpoints.
/// </summary>
public sealed record ValveOperationResult(
    ValveCommandOutcome Outcome,
    IrrigationEventDto? Event = null,
    string? ErrorDetail = null);

/// <summary>
/// Valve actuator command handler &amp; telemetry query service (BACK-306).
/// Manages irrigation_events lifecycle transitions (PENDING -&gt; IN_PROGRESS -&gt; COMPLETED / ABORTED),
/// dispatches VALVE_TRIGGER_OPEN / VALVE_TRIGGER_CLOSE commands over MQTT, and serves
/// irrigation-api-contract.md endpoints (§2, §3, §4, §5).
/// </summary>
public interface IValveActuatorService
{
    /// <summary>
    /// Executes one valve lifecycle sweep:
    ///   1. Transitions expired IN_PROGRESS events to COMPLETED and publishes VALVE_TRIGGER_CLOSE.
    ///   2. Transitions due PENDING events to IN_PROGRESS and publishes VALVE_TRIGGER_OPEN.
    /// </summary>
    Task<ValveCycleSummaryDto> ProcessLifecycleCycleAsync(
        DateTime? utcNow = null,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Returns live valve status (valveState, activeEvent, nextScheduledEvent, lastEvent, serverTime)
    /// per irrigation-api-contract.md §3. Returns null if the parcel does not exist.
    /// </summary>
    Task<IrrigationStatusDto?> GetParcelIrrigationStatusAsync(
        Guid parcelId,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Starts a manual irrigation override run (allowed durations: 15, 30, 45, or 60 minutes)
    /// per irrigation-api-contract.md §4.
    /// </summary>
    Task<ValveOperationResult> StartManualIrrigationAsync(
        Guid parcelId,
        int durationMinutes,
        Guid? triggeredByUserId = null,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Aborts a PENDING or IN_PROGRESS irrigation run and dispatches VALVE_TRIGGER_CLOSE over MQTT
    /// per irrigation-api-contract.md §5.
    /// </summary>
    Task<ValveOperationResult> AbortIrrigationEventAsync(
        Guid parcelId,
        Guid eventId,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Returns historical telemetry readings + FAO-56 forecast projections + overlapping irrigation events
    /// for window = 24h | 7d | 30d per irrigation-api-contract.md §2. Returns null if parcel does not exist.
    /// </summary>
    Task<ParcelTelemetrySeriesDto?> GetParcelTelemetrySeriesAsync(
        Guid parcelId,
        string window,
        CancellationToken cancellationToken = default);
}
