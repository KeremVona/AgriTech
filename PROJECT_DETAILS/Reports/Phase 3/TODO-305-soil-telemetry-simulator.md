# TODO-305 Completion Report: Virtual Soil Sensor Telemetry Simulator

**Status:** DONE  
**Task ID:** BACK-305 / TODO-305  
**Assignee:** Backend Engineer  
**Phase:** Phase 3 — Telemetry Simulator & Dynamic FAO-56 Irrigation Engine  
**Branch:** `feat/backend-todo305-soil-telemetry-simulator`  

---

## 1. Executive Summary

Implemented the **Virtual Soil Sensor Telemetry Simulator** (`SoilTelemetrySimulatorWorker`) modeling realistic hourly/sub-hourly volumetric soil moisture decay driven by FAO-56 crop evapotranspiration ($ET_c$), diurnal sinusoidal temperature and ambient humidity cycles, gravitational drainage above Field Capacity, and Li-ion battery voltage discharge.

The simulator operates on an internal virtual clock ticking every **5–60 simulated minutes**, keeps strictly bounded $O(\text{active parcels})$ in-memory state for leak-free 24-hour+ execution, and publishes standardized Phase 3 `SensorTelemetryMessage` JSON packets directly to Eclipse Mosquitto on `agri/telemetry/{parcelId}` using the least-privilege `agritech_simulator` Mosquitto identity configured in **BACK-304**.

---

## 2. Deliverables & Acceptance Criteria Matrix

| Deliverable / Criterion | Requirement | Verification Method | Status |
| :--- | :--- | :--- | :---: |
| **`SoilTelemetrySimulatorWorker`** | Background worker running an internal virtual clock ticking every 5–60 simulated minutes | `SoilTelemetrySimulatorWorker` + `SoilSimulatorOptions` (`ValidateOnStart` 5–60 min) + `verify_soil_simulator.ps1` | **PASSED** |
| **Diurnal Temperature Generator** | Sinusoidal daytime heating & nighttime cooling: $T(t) = T_{\text{avg}} + \Delta T \cdot \sin\left(\frac{2\pi(t-9)}{24}\right)$ | `SoilPhysicsEngine.ComputeDiurnalTemperature` + landmark unit tests (`t=3` min, `t=9` avg, `t=15` max, `t=21` avg, `0/24` wrap) | **PASSED** |
| **Dynamic Hourly $ET_c$ Moisture Decay** | Volumetric water content reduction driven by FAO-56 $ET_c = K_c \times ET_0$ | Analytical half-sine solar integrator conserving 100% of daily $ET_c$ across 5, 15, 30, and 60 min ticks (`SoilTelemetrySimulatorTests`) | **PASSED** |
| **Direct Mosquitto MQTT Publisher** | Pushes standardized `SensorTelemetryMessage` packets directly to Mosquitto | `MosquittoTelemetryPublisher` (`agritech_simulator`, QoS 1, single reused connection) + `SoilSimulatorBrokerIntegrationTests` + `verify_soil_simulator.ps1` (`Published=3 -> Received=3`) | **PASSED** |
| **Acceptance Criterion 1** | Virtual soil moisture decreases continuously during daylight hours and stabilizes at night | Verified at 60-min, 15-min, and 5-min resolutions + live 24h Mosquitto integration test (`06:00->18:00` continuous drop; `18:00->06:00` exact stabilization) | **PASSED** |
| **Acceptance Criterion 2** | Packets publish consistently without memory leaks over 24-hour simulation loops | 72-hour (3×24h = 864 five-minute ticks × 10 parcels = 8,640 packets) soak test with `< 2 MB` heap delta, zero publish drops, and deleted-parcel state pruning | **PASSED** |

---

## 3. Biophysical Model & Architecture

### 3.1 Diurnal Sinusoidal Cycle (`SoilPhysicsEngine`)
- **Temperature:** $T(t) = T_{\text{avg}} + \Delta T \cdot \sin\left(\frac{2\pi(t - 9)}{24}\right)$ where $T_{\text{avg}} = \frac{T_{\max} + T_{\min}}{2}$ and $\Delta T = \frac{T_{\max} - T_{\min}}{2}$.
- **Ambient Relative Humidity:** Inverse sinusoidal phase clamped to $[15\%, 98\%]$, peaking at 03:00 (coolest) and bottoming at 15:00 (warmest).

### 3.2 Tick-Granularity-Invariant Hourly $ET_c$ Soil Moisture Decay
- Daily crop evapotranspiration combines **BACK-301** (`weather_cache.et0_mm`) and **BACK-302** (`ICropPhenologyService.CalculateCurrentKc` & `CalculateEffectiveRootDepthMeters`): $ET_{c,\text{daily}} = K_c(t) \times ET_0$.
- Daylight stomatal demand follows a normalized half-sine solar profile integrated analytically over each tick $[a, b] \cap [t_{\text{sunrise}}, t_{\text{sunset}}]$:
  $$f_{\text{tick}} = \frac{1}{2}\left[\cos\left(\pi \frac{a - t_{\text{sunrise}}}{D_{\text{day}}}\right) - \cos\left(\pi \frac{b - t_{\text{sunrise}}}{D_{\text{day}}}\right)\right]$$
- Nighttime intervals yield exact $f_{\text{tick}} = 0$ (exact nighttime moisture stabilization). Summing $f_{\text{tick}}$ over any 24-hour tick granularity (5, 15, 30, or 60 min) equals exact `1.000000`.
- Volumetric water content conversion uses FAO-56 root-zone depth: $\Delta\theta_{\%} = \frac{ET_{c,\text{tick}}\,(\text{mm})}{10 \cdot Z_r\,(\text{m})}$, with 6-decimal internal precision to eliminate sub-hourly rounding drift, water-stress attenuation below Wilting Point, gravitational drainage above Field Capacity governed by `hydraulic_conductivity`, and an irrigation rebound queue (`QueueIrrigationRebound`) ready for **TODO-306**.

### 3.3 Least-Privilege Mosquitto Publishing & Bounded Memory
- `MosquittoTelemetryPublisher` authenticates directly to Mosquitto with `agritech_simulator` (`topic write agri/telemetry/+`), reusing a single MQTTnet v5 TCP connection with bounded exponential backoff (`MqttReconnectBackoff`).
- `EfCoreSimulatorParcelSource` uses short-lived DI scopes, `.AsNoTracking()`, exact-date indexed `weather_cache` queries (with a bounded $\pm 14$-day fallback window), and new-parcel-only `sensor_telemetry` seed queries.

---

## 4. Code Review Audit & Hardening Fixes

An independent 5-axis `code-reviewer` audit was conducted before commit. Every Required, Optional, and Nit finding was resolved and verified:

1. **Required — Bounded DB Queries (`EfCoreSimulatorParcelSource`):** Replaced unbounded `weather_cache` reads with exact `ForecastDate == simulatedDate` indexed lookup (+ bounded $\pm 14$-day fallback only for missing parcels), and skipped `sensor_telemetry` `GroupBy` queries for already-initialized parcels via `alreadyInitializedParcelIds`.
2. **Required — Shutdown / Dispose Concurrency (`MosquittoTelemetryPublisher`, `SoilTelemetrySimulatorWorker`):** Added `_isShuttingDown` guard and locked `DisconnectAsync` to prevent orphaned sockets during in-flight connects, guarded `SemaphoreSlim.Release()` against `ObjectDisposedException`, and moved virtual clock advancement to post-loop completion.
3. **Required — Thread Safety & Pruning (`SoilTelemetrySimulatorWorker`):** Projected immutable `ToSnapshot()` before sorting by `ParcelName`, pruned `_pendingIrrigationReboundMm` independently of `_parcelStates` to eliminate TOCTOU leaks, and fixed the 1-tick off-by-one in `ParcelRefreshIntervalTicks`.
4. **Required — Production Security (`SimulatorController`, `appsettings.json`):** Set `SoilSimulator:Enabled` to `false` in base `appsettings.json` (enabled in `appsettings.Development.json`) and redacted per-parcel IDs/hardware UIDs outside Development in `SimulatorController`.
5. **Required — Complete Startup & Soil Bounds Validation (`Program.cs`, `SoilPhysicsEngine`, `EfCoreSimulatorParcelSource`):** Added full `ValidateOnStart()` checks (battery bounds $\le 9.99\text{V}$, non-negative discharge rates, reconnect backoff bounds, `InitialAvailableWaterFraction` in $(0, 1]$), `0 <= WP < FC <= Sat <= 100` enforcement, and `NormalizeSoilBounds` clamping.
6. **Required / Optional — Shared Backoff & Expanded Tests:** Extracted `MqttReconnectBackoff` to decouple publisher from `MqttClientService`, added midnight-crossing/water-stress/normalization/backoff/redaction tests, read env-var passwords in integration tests, and enhanced `verify_soil_simulator.ps1` with `$PSScriptRoot` resolution and live temporary field/parcel seeding + cleanup.

---

## 5. Created and Modified Files

### Created
- `backend/Configuration/SoilSimulatorOptions.cs` — Strongly-typed `"SoilSimulator"` options (5–60 min simulated tick, wall-clock interval, Mosquitto `agritech_simulator` settings, physical fallbacks, battery & solar window constants).
- `backend/Messaging/MqttReconnectBackoff.cs` — Shared exponential backoff + jitter helper used by both `MqttClientService` and `MosquittoTelemetryPublisher`.
- `backend/Services/ISoilPhysicsEngine.cs` & `backend/Services/SoilPhysicsEngine.cs` — Pure, stateless biophysical engine implementing diurnal sinusoidal temperature/humidity, analytical solar-weighted $ET_c$ decay, gravitational drainage, and battery discharge.
- `backend/Services/ISimulatorMqttPublisher.cs` & `backend/Services/MosquittoTelemetryPublisher.cs` — Dedicated MQTTnet v5 telemetry publisher connecting directly to Mosquitto with `agritech_simulator` credentials and connection reuse.
- `backend/Services/ISimulatorParcelSource.cs` & `backend/Services/EfCoreSimulatorParcelSource.cs` — Scoped, `AsNoTracking()`, date-bounded EF Core parcel/weather/telemetry loader.
- `backend/Services/ISoilTelemetrySimulator.cs` & `backend/Services/SoilTelemetrySimulatorWorker.cs` — Hosted background simulator worker with internal virtual clock, O(active parcels) bounded state, parcel pruning, and TODO-306 irrigation rebound hook.
- `backend/Controllers/SimulatorController.cs` — `GET /api/v1/simulator/status` diagnostic endpoint with non-Development parcel redaction.
- `tests/AgriTech.Api.Tests/SoilTelemetrySimulatorTests.cs` — Unit & 72-hour (8,640-packet) memory-stability soak tests.
- `tests/AgriTech.Api.Tests/SoilSimulatorBrokerIntegrationTests.cs` — Live 24-hour Docker Mosquitto pub/sub integration test (`[Trait("Category", "Integration")]`).
- `backend/scripts/verify_soil_simulator.ps1` — 4-stage live DB -> Simulator -> Mosquitto -> Backend acceptance verification script.
- `PROJECT_DETAILS/Reports/Phase 3/TODO-305-soil-telemetry-simulator.md` — This completion report.

### Modified
- `backend/Services/MqttClientService.cs` — Delegated `ComputeReconnectDelay` to shared `MqttReconnectBackoff`.
- `backend/Program.cs` — Registered `SoilSimulatorOptions` with `ValidateOnStart()`, physics engine, parcel source, MQTT publisher, and `SoilTelemetrySimulatorWorker` (`ISoilTelemetrySimulator` + `IHostedService`).
- `backend/appsettings.json` — Added `"SoilSimulator"` block (`Enabled: false`, empty `Password` for safe production default).
- `backend/appsettings.Development.json` — Enabled `"SoilSimulator"` with local dev `agritech_simulator_dev_pwd`.
- `.env.example` — Documented `SoilSimulator__*` ASP.NET Core environment override keys.

---

## 6. Verification Results

```text
dotnet test tests/AgriTech.Api.Tests --no-restore
Başarılı! - Başarısız: 0, Başarılı: 167, Atlanan: 0, Toplam: 167, Süre: 3 s

dotnet test tests/AgriTech.Api.AdvisoryTests --no-restore
Başarılı! - Başarısız: 0, Başarılı: 14, Atlanan: 0, Toplam: 14, Süre: 1 s

powershell -ExecutionPolicy Bypass -File backend/scripts/verify_soil_simulator.ps1
[Test 1] postgres=healthy, mosquitto=healthy [PASS]
[Test 2] SimulatedClock=2026-11-27T01:00:00+00:00, Ticks=3 [PASS]
[Test 3] ActiveParcels=1, Published=3, Node=sim-node-aa0b5003-01, VWC=20.57%, Temp=25.95C, Batt=4.15V [PASS]
[Test 4] Backend MQTT Connected=True, Subscribed=agri/telemetry/#, Received=3 [PASS]
ALL 4 BACK-305 ACCEPTANCE VERIFICATION TESTS PASSED!
```
