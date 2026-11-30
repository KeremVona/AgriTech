using System.Security.Claims;
using AgriTech.Api.Models.DTOs;
using AgriTech.Api.Services;
using Microsoft.AspNetCore.Mvc;

namespace AgriTech.Api.Controllers;

/// <summary>
/// Valve actuator command &amp; telemetry ingestion endpoints completing the Phase 3
/// irrigation-api-contract.md (§2, §3, §4, §5) and BACK-306 operational diagnostics.
/// Note: Protect state-mutating valve endpoints (irrigate-manual, abort) and ingestion diagnostics
/// with Operator/Admin [Authorize] policies once authentication middleware is enabled in production.
/// </summary>
[ApiController]
[Produces("application/json")]
public class ValveActuatorController : ControllerBase
{
    private readonly IValveActuatorService _valveActuatorService;
    private readonly ITelemetryIngestionService _ingestionService;
    private readonly IHostEnvironment _environment;

    public ValveActuatorController(
        IValveActuatorService valveActuatorService,
        ITelemetryIngestionService ingestionService,
        IHostEnvironment environment)
    {
        _valveActuatorService = valveActuatorService ?? throw new ArgumentNullException(nameof(valveActuatorService));
        _ingestionService = ingestionService ?? throw new ArgumentNullException(nameof(ingestionService));
        _environment = environment ?? throw new ArgumentNullException(nameof(environment));
    }

    /// <summary>
    /// Returns time-series soil moisture telemetry, FAO-56 forecast projections, and overlapping irrigation events
    /// per irrigation-api-contract.md §2 (window = 24h | 7d | 30d).
    /// </summary>
    [HttpGet("api/v1/parcels/{parcelId:guid}/telemetry")]
    [ProducesResponseType(typeof(ParcelTelemetrySeriesDto), StatusCodes.Status200OK)]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status400BadRequest)]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status404NotFound)]
    public async Task<ActionResult<ParcelTelemetrySeriesDto>> GetParcelTelemetry(
        Guid parcelId,
        [FromQuery] string window = "7d",
        CancellationToken cancellationToken = default)
    {
        var normalizedWindow = string.IsNullOrWhiteSpace(window) ? "7d" : window.Trim().ToLowerInvariant();
        if (normalizedWindow is not ("24h" or "7d" or "30d"))
        {
            return Problem(
                title: "Invalid Telemetry Window",
                detail: "Query parameter 'window' must be one of: '24h', '7d', or '30d'.",
                statusCode: StatusCodes.Status400BadRequest);
        }

        var series = await _valveActuatorService.GetParcelTelemetrySeriesAsync(parcelId, normalizedWindow, cancellationToken);
        if (series is null)
        {
            return Problem(
                title: "Parcel Not Found",
                detail: $"Parcel with ID '{parcelId}' does not exist.",
                statusCode: StatusCodes.Status404NotFound);
        }

        return Ok(series);
    }

    /// <summary>
    /// Returns live valve state (CLOSED | OPENING | PUMPING | STOPPING), active/next/last irrigation runs,
    /// and server UTC time per irrigation-api-contract.md §3.
    /// </summary>
    [HttpGet("api/v1/parcels/{parcelId:guid}/irrigation/status")]
    [ProducesResponseType(typeof(IrrigationStatusDto), StatusCodes.Status200OK)]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status404NotFound)]
    public async Task<ActionResult<IrrigationStatusDto>> GetParcelIrrigationStatus(
        Guid parcelId,
        CancellationToken cancellationToken = default)
    {
        var status = await _valveActuatorService.GetParcelIrrigationStatusAsync(parcelId, cancellationToken);
        if (status is null)
        {
            return Problem(
                title: "Parcel Not Found",
                detail: $"Parcel with ID '{parcelId}' does not exist.",
                statusCode: StatusCodes.Status404NotFound);
        }

        return Ok(status);
    }

    /// <summary>
    /// Starts a manual irrigation override run (durationMinutes: 15, 30, 45, or 60)
    /// per irrigation-api-contract.md §4. Returns 202 Accepted on success or 409 Conflict if a run is already active.
    /// </summary>
    [HttpPost("api/v1/parcels/{parcelId:guid}/irrigate-manual")]
    [ProducesResponseType(typeof(IrrigationEventDto), StatusCodes.Status202Accepted)]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status400BadRequest)]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status404NotFound)]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status409Conflict)]
    public async Task<ActionResult<IrrigationEventDto>> StartManualIrrigation(
        Guid parcelId,
        [FromBody] ManualIrrigationRequestDto? request,
        CancellationToken cancellationToken = default)
    {
        if (request is null)
        {
            return Problem(
                title: "Missing Request Body",
                detail: "Request body with 'durationMinutes' (15, 30, 45, or 60) is required.",
                statusCode: StatusCodes.Status400BadRequest);
        }

        Guid? operatorUserId = TryGetAuthenticatedUserId();
        var result = await _valveActuatorService.StartManualIrrigationAsync(
            parcelId,
            request.DurationMinutes,
            operatorUserId,
            cancellationToken);

        return result.Outcome switch
        {
            ValveCommandOutcome.Success => Accepted(result.Event),
            ValveCommandOutcome.BadRequest => Problem(
                title: "Invalid Manual Irrigation Duration",
                detail: result.ErrorDetail,
                statusCode: StatusCodes.Status400BadRequest),
            ValveCommandOutcome.NotFound => Problem(
                title: "Parcel Not Found",
                detail: result.ErrorDetail,
                statusCode: StatusCodes.Status404NotFound),
            ValveCommandOutcome.Conflict => Problem(
                title: "Irrigation Run Already Active",
                detail: result.ErrorDetail,
                statusCode: StatusCodes.Status409Conflict),
            _ => Problem(
                title: "Unexpected Valve Operation Error",
                detail: result.ErrorDetail,
                statusCode: StatusCodes.Status500InternalServerError)
        };
    }

    /// <summary>
    /// Aborts a PENDING or IN_PROGRESS irrigation run and dispatches VALVE_TRIGGER_CLOSE over MQTT
    /// per irrigation-api-contract.md §5. Returns 503 Service Unavailable if an active valve close cannot reach Mosquitto.
    /// </summary>
    [HttpPost("api/v1/parcels/{parcelId:guid}/irrigation/{eventId:guid}/abort")]
    [ProducesResponseType(typeof(IrrigationEventDto), StatusCodes.Status200OK)]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status404NotFound)]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status409Conflict)]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status503ServiceUnavailable)]
    public async Task<ActionResult<IrrigationEventDto>> AbortIrrigation(
        Guid parcelId,
        Guid eventId,
        CancellationToken cancellationToken = default)
    {
        var result = await _valveActuatorService.AbortIrrigationEventAsync(parcelId, eventId, cancellationToken);
        return result.Outcome switch
        {
            ValveCommandOutcome.Success => Ok(result.Event),
            ValveCommandOutcome.NotFound => Problem(
                title: "Irrigation Event Not Found",
                detail: result.ErrorDetail,
                statusCode: StatusCodes.Status404NotFound),
            ValveCommandOutcome.Conflict => Problem(
                title: "Irrigation Run Already Finished",
                detail: result.ErrorDetail,
                statusCode: StatusCodes.Status409Conflict),
            ValveCommandOutcome.ServiceUnavailable => Problem(
                title: "Valve Actuator Broker Unavailable",
                detail: result.ErrorDetail,
                statusCode: StatusCodes.Status503ServiceUnavailable),
            _ => Problem(
                title: "Unexpected Valve Abort Error",
                detail: result.ErrorDetail,
                statusCode: StatusCodes.Status500InternalServerError)
        };
    }

    /// <summary>
    /// Returns live MQTT telemetry batch ingestion throughput and measured PostgreSQL persistence latency metrics.
    /// Detailed queue/error internals are redacted outside Development environments.
    /// </summary>
    [HttpGet("api/v1/telemetry/ingestion/status")]
    [ProducesResponseType(typeof(TelemetryIngestionStatusDto), StatusCodes.Status200OK)]
    public ActionResult<TelemetryIngestionStatusDto> GetIngestionStatus()
    {
        var status = _ingestionService.GetStatus();
        if (_environment.IsDevelopment())
        {
            return Ok(status);
        }

        return Ok(new TelemetryIngestionStatusDto(
            Enabled: status.Enabled,
            IsRunning: status.IsRunning,
            PendingQueueDepth: 0,
            TotalMessagesReceived: 0,
            TotalRowsPersisted: 0,
            TotalMessagesDropped: 0,
            TotalBatchesFlushed: 0,
            TotalBatchErrors: 0,
            AutomatedEventsTriggered: 0,
            LastPersistenceLatencyMs: 0.0,
            AveragePersistenceLatencyMs: 0.0,
            MaxPersistenceLatencyMs: 0.0,
            LastBatchFlushedAtUtc: null));
    }

    private Guid? TryGetAuthenticatedUserId()
    {
        var raw = User?.FindFirstValue(ClaimTypes.NameIdentifier) ?? User?.FindFirstValue("sub");
        return Guid.TryParse(raw, out var userId) && userId != Guid.Empty ? userId : null;
    }
}
