# Phase 3 Review: TODO-305 and TODO-306 (live testing)

**Date:** 2026-11-30
**Reviewed by:** Kerem (frontend), working with Claude
**Code reviewed:** `main` at `c787fed` (PR #34 TODO-305 soil simulator, PR #35 TODO-306 valve actuator and telemetry ingestion)
**Outcome:** Everything runs and the frontend works against the real API. **Two issues need a fix before Phase 3 can be closed** (section 3). Nothing in the repo was changed during the review.

---

## 1. Summary

| Area | Result |
|---|---|
| Build | Clean: 0 warnings, 0 errors |
| Unit tests | 169 / 169 (`AgriTech.Api.Tests`) and 14 / 14 (`AgriTech.Api.AdvisoryTests`) pass |
| Live integration tests (Docker Postgres + Mosquitto) | All Phase 3 ones pass, **including `ValveActuatorClosedLoopIntegrationTests`**, which your report says could not be run because Docker was off |
| Full pipeline | Simulator → Mosquitto → ingestion → `sensor_telemetry` → API works. Warm persistence latency about 21 ms per batch |
| API contract (`irrigation-api-contract.md`) | Frontend in strict `api` mode (no sample fallback) accepted every response. No "malformed response" errors |
| Manual watering | Start → 202, second start → 409, bad duration → 400 with a readable message, abort → 200 + `ABORTED` + close command published |
| **Simulator time vs real time** | **Problem**: see 3.1 |
| **One-active-run index** | **Problem**: no migration, see 3.2 |

---

## 2. How it was tested

So you can repeat it:

1. Start the containers: `docker compose up -d postgres mosquitto` (root `.env` copied from `.env.example`).
2. Run the tests:
   - `dotnet build tests/AgriTech.Api.Tests/AgriTech.Api.Tests.csproj`
   - `dotnet test tests/AgriTech.Api.Tests` (with `DB_CONNECTION_STRING` set, see 4.2)
   - `dotnet test tests/AgriTech.Api.AdvisoryTests`
3. Run the API on `http://localhost:5051` (launch profile `http`, Development environment).
4. Create a field and a tomato parcel through `POST /api/v1/fields` and `POST /api/v1/parcels`. This uses the same bodies as `verify_valve_actuator.ps1`: sandy loam, 500 L/min, polygon about 0.008° × 0.008°, which is roughly 60 ha.
5. Check the status endpoints `/api/v1/mqtt/status`, `/api/v1/simulator/status` and `/api/v1/telemetry/ingestion/status`.
6. Check the contract endpoints for the parcel: `water-budget`, `telemetry?window=24h|7d`, `irrigation/status`.
7. Open the water dashboard (`/parcels/{id}/irrigation`) with `VITE_IRRIGATION_DATA_MODE=api`, then:
   - click "Water now" for 30 min
   - try a second run with curl
   - try an invalid duration with curl
   - click "Emergency stop"
8. Check `irrigation_events` and the MQTT published count after each step.
9. Delete the test field afterwards. The database was left empty, as it was before.

---

## 3. Issues to fix

### 3.1 Simulator clock runs about 720× faster than the rest of the system (important)

**What happens**
- The simulator advances its own clock by `SimulatedTickMinutes = 60` every `RealTickIntervalMs = 5000` (`backend/appsettings.json`, `SoilSimulator` section). That is 60 simulated minutes every 5 real seconds, about 720× real time.
- Each packet is stamped with the simulated time: `Timestamp = tickEndUtc` (`backend/Services/SoilTelemetrySimulatorWorker.cs`, around line 300).
- Everything else runs in real time:
  - the API
  - the valve worker (`ValveDurationAccelerationFactor = 1.0`)
  - the dashboard

**What we saw**
1. **Readings dated in the future:** within about a minute of starting, the simulated clock was a day ahead. All 43 stored readings were dated 1–2 December while the real time was 30 November 20:00.
2. **Empty chart:**
   - `GET /telemetry` only returns readings up to the real current time: `t.Timestamp <= nowUtc` in `ValveActuatorService.cs`, around line 511.
   - So every point came back without `soilMoisturePct`, and the chart said "No sensor readings yet for this window" for 24 h and 7 d.
   - At the same time, `water-budget` reported a `latestReadingAt` in the future.
3. **Watering is applied for only one tick:**
   - A 30-minute manual run is consumed by the simulator in **one 5-second tick**, because 30 simulated minutes is less than one 60-minute tick (`ConsumeActiveValveIrrigationDepthMm`).
   - The backend and the dashboard keep the run `IN_PROGRESS` / "Pumping" for 30 **real** minutes.
   - `simulator/status` showed `isValveActive: false` a few seconds after the run started.
4. **Soil dries while "Pumping":** during the run the simulated soil kept drying at 720× speed. On the dashboard the gauge moved from "Comfortable" to "Watch" while the valve card said "Pumping".

**Why it matters**
For the demo, the chart stays empty and watering appears to do nothing. Readings dated in the future would also confuse anything that compares against "now":
- the MAD trigger checks
- the frontend's "data is stale" logic
- Phase 6 analytics

**Suggested fixes (pick one)**
- **A. Recommended:** keep the fast virtual clock for the *physics* (diurnal cycle, ETc), but stamp each packet with **real time** (`DateTimeOffset.UtcNow`).
  - The chart, gauge and valve all stay in real time.
  - The soil still changes visibly fast in the demo.
  - The valve session in the simulator should then be measured in real minutes too, so the run lasts as long as the dashboard says.
- **B.** Run the simulator at real speed in Development: `SimulatedTickMinutes = 5`, `RealTickIntervalMs = 300000`.
  - This is simple and correct.
  - But the soil changes slowly, which is less impressive for a demo.
- **C.** Keep the speed-up but apply the **same** factor everywhere:
  - `ValveDurationAccelerationFactor = 720`
  - the telemetry endpoint and water budget use the simulator's clock as "now"
  - This is the most work and the easiest to get wrong.

**How to check the fix**
1. Start the stack and create a parcel.
2. After a few ticks, `GET /telemetry?window=24h` should return points with `soilMoisturePct`.
3. The chart should draw a line.
4. `latestReadingAt` should not be later than the current time.
5. During a manual run, the simulator should report `isValveActive: true` until the run ends, and moisture should rise.

### 3.2 Missing migration for `uq_irrigation_events_one_active_per_parcel` (important)

**What happens**
- TODO-306 adds the partial unique index in the model (`backend/Data/AgriTechDbContext.cs`, around line 323: `WHERE status = 'IN_PROGRESS'`).
- **No migration was added.** The newest migration is still `20261119183848_AddDiseaseAdvisoriesCache`.
- `db.Database.Migrate()` at startup logs "No migrations were applied", and the index does not exist. After startup `irrigation_events` only has `irrigation_events_pkey` and `idx_irrigation_events_parcel_id`.

**Why it matters**
The TODO-306 report lists this index as the database-level guarantee against two valves running at once on the same parcel. On a real database it is missing.
- The in-process per-parcel lock still protects a single API instance.
- But the stated guarantee is not there, and the EF model snapshot no longer matches the migrations.
- The next person to add a migration will get this index mixed into theirs.

**Fix**
```
dotnet ef migrations add AddOneActiveIrrigationPerParcelIndex --project backend
```
Then check that the generated `Up()` creates the partial index with the `WHERE status = 'IN_PROGRESS'` filter, and commit it together with the updated `AgriTechDbContextModelSnapshot.cs`.

---

## 4. Smaller notes

### 4.1 Watering is hard to see on large parcels (demo note, not a bug)
- 30 min × 500 L/min = 15,000 L.
- Spread over about 60 ha with 0.88 efficiency, that is about 0.02 mm of water.
- So moisture barely moves even when the valve is applied correctly. The physics is right.
- For the demo, use a small parcel (about 1 ha) or a much higher flow rate. Otherwise "watering visibly raises moisture" will not be visible.
- `verify_valve_actuator.ps1` uses the same 60 ha parcel. Its "moisture went up" check passes on a tiny increase.

### 4.2 Two weather integration tests ignore `DB_CONNECTION_STRING`
- `WeatherIngestionServiceIntegrationTests` hard-codes `Host=localhost;Port=5432;…` (constructor, around line 25).
- The other integration tests read `DB_CONNECTION_STRING` first, for example `ValveActuatorClosedLoopIntegrationTests`, line 37.
- Make the weather tests do the same, so everyone can point all live tests at their own database.

### 4.3 `hoursUntilTrigger`, ETc and forecast points are empty for new parcels
- `water-budget` only estimates `hoursUntilTrigger` when `weather_cache` has a row for the parcel and date (`IrrigationSchedulingEngine.cs`, around line 548).
- The telemetry series only has `etcMm` and forecast points with weather data.
- The weather job runs every 24 h with `RunAtStartup: false`, so a newly created parcel shows:
  - "Not enough data to estimate" on the gauge
  - no ETc
  - no forecast line

  This lasts until the first daily run.
- Suggestion: in Development, run weather ingestion at startup or when a parcel is created, so a fresh demo parcel has everything right away.

### 4.4 Ingestion latency
- The first batches after startup were slower (average 54 ms, max 116 ms over the first 3 batches).
- When warm, it was about 21 ms, so the < 50 ms target holds in steady state.
- Worth mentioning in the report as cold-start behaviour.

### 4.5 API port in the root `.env.example`
- **Wrong API port in the root example:** the root `.env.example` has `VITE_API_BASE_URL=http://localhost:5000` and `BACKEND_PORT=5000`, but the API runs on **5051** (`launchSettings.json`). `frontend/.env.example` already uses 5051. The root example should say 5051 too.

---

## 5. What worked well

- The contract shapes are exactly right:
  - UPPERCASE enums
  - percent vs. fraction
  - `[]` instead of `null` for events
  - Problem Details messages that the dashboard shows as-is

  The dashboard needed no changes.
- MQTT security works as described:
  - anonymous connections rejected
  - least-privilege ACL enforced
  - the simulator's subscription grant checked
- Manual run lifecycle and abort, including publishing the close command, work end to end from the UI.
- The test suite is thorough and the live tests are easy to run once Docker is up.

---

## 6. To close Phase 3

- [ ] Fix 3.1 (simulator time). Check that the chart shows live readings and that a manual run raises moisture for its full length.
- [ ] Add the migration for 3.2 and check the index exists after startup.
- [ ] Optional: 4.2 (test connection string), 4.3 (weather data for new parcels), 4.5 (root `.env.example` port).
- [ ] Re-run `dotnet test tests/AgriTech.Api.Tests` with Docker up, and `verify_valve_actuator.ps1` / `verify_soil_simulator.ps1`.

After that, the frontend side will run one last check of the water dashboard in `api` mode.
