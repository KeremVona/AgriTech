using AgriTech.Api.Services;
using Microsoft.AspNetCore.Mvc;

namespace AgriTech.Api.Controllers;

/// <summary>
/// Diagnostic endpoint exposing the live state of the Virtual Soil Sensor Telemetry Simulator (BACK-305).
/// Note: Protect with Admin/Operator authorization policy once authentication middleware is enabled in production.
/// </summary>
[ApiController]
[Route("api/v1/[controller]")]
[Produces("application/json")]
public class SimulatorController : ControllerBase
{
    private readonly ISoilTelemetrySimulator _simulator;
    private readonly IHostEnvironment _environment;

    public SimulatorController(ISoilTelemetrySimulator simulator, IHostEnvironment environment)
    {
        _simulator = simulator ?? throw new ArgumentNullException(nameof(simulator));
        _environment = environment ?? throw new ArgumentNullException(nameof(environment));
    }

    /// <summary>
    /// Returns the current simulated clock, throughput counters, MQTT publisher status,
    /// and per-parcel virtual sensor register snapshots.
    /// Per-parcel identifiers and hardware UIDs are redacted outside Development environments.
    /// </summary>
    [HttpGet("status")]
    [ProducesResponseType(typeof(SimulatorStatusDto), StatusCodes.Status200OK)]
    public ActionResult<SimulatorStatusDto> GetStatus()
    {
        var status = _simulator.GetStatus();
        if (_environment.IsDevelopment())
        {
            return Ok(status);
        }

        return Ok(status with { Parcels = Array.Empty<SimulatedParcelSnapshotDto>() });
    }
}
