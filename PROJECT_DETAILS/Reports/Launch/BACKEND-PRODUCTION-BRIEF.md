# Backend production brief (public demo launch)

**For:** backend developer (owns `backend/` and `ml-service/`).
**Read by:** frontend developer (section 5 is the contract).
**Branch checked:** `ui/launch-prep`. Read-only review. No code was changed.
**Related:** `PROJECT_DETAILS/Reports/Phase 3/PHASE-3-REVIEW.md` (simulator clock 720x, missing migration). Not repeated here. Fix those too.

---

## 1. Goal and decisions

- Goal: a public portfolio site for employers. No real farmers.
- Visitors use an interactive demo with **no login**. They scan leaves, draw/edit parcels, start/stop watering.
- Protection is: **rate limits per IP**, **caps on paid AI calls** (Gemini), and a **nightly reset** of demo data to a seeded state.
- Because there is no login, every endpoint is public. Assume someone will script it. Limits must live in the backend.

---

## 2. Current state

| Area | Status (verified) | Risk |
|---|---|---|
| Rate limiting | None. No `AddRateLimiter` / `UseRateLimiter` (Program.cs). ML service has none either. | High |
| Gemini cost | `POST /advisories/resolve` is cache-first, but `force_refresh:true` skips the cache. Any `<crop>/<condition>` key passes the regex. Unlimited paid calls. | High |
| Auth | None. `app.UseAuthorization()` (Program.cs:202) with no scheme, no `[Authorize]`. Fine for the demo, but then limits are the only guard. | Accepted |
| CORS | Hard-coded `localhost:5173/3000` (Program.cs:17-25). Prod site will be blocked. | High (breaks launch) |
| Migrations / seed | Only run when `IsDevelopment()` (Program.cs:138-170). Prod DB starts empty, no dev owner. | High (breaks launch) |
| Simulator | `SoilSimulator.Enabled=false` in appsettings.json; true only in appsettings.Development.json. In Production there is no telemetry, so watering demo shows nothing. | High (breaks demo) |
| Secrets | Gemini key empty in appsettings.json, read from `Gemini:ApiKey` or env `GEMINI_API_KEY` (GeminiAdvisoryClient.cs:35-37). OK. DB password `postgres` is in both appsettings files. MQTT passwords empty in base, dev passwords in Development file and in compose/entrypoint defaults. | Medium |
| Exception handling | Custom middleware only maps `ArgumentException`, `TopologyException`, `JsonException` to 400 (Program.cs:175-196). No `AddProblemDetails` / `UseExceptionHandler`. It runs **before** `UseCors`, so its 400 responses carry no CORS headers. | Medium |
| Error detail leaks | Middleware returns `ex.Message`. FieldsController returns raw Postgres message (FieldsController.cs:127, 181). | Low-Medium |
| Request size | No Kestrel / `RequestSizeLimit` config anywhere. Default body limit is 30 MB. No cap on polygon vertex count. `FieldNotes` has no `MaxLength` (CropScanDtos.cs:72). | Medium |
| Upload validation | Backend has no file upload. Frontend sends images straight to ML service. ML service checks MIME, 10 MB cap, empty file, Pillow decode, 40M pixel cap (main.py). | Low |
| Security headers | None. | Low-Medium |
| HTTPS / proxy | `UseHttpsRedirection()` (Program.cs:200), no `UseForwardedHeaders`. Behind a proxy, client IP will be the proxy IP. | High for rate limits |
| Health checks | None on backend. ML has `/health/live`, `/health/ready`, `/api/v1/health`. | Medium |
| Diagnostics | `/mqtt/status`, `/simulator/status`, `/telemetry/ingestion/status` redact some fields outside Development. `MqttController` still returns `LastError`. `/mqtt/topics` is open. | Low |
| Template code | `WeatherForecastController.cs` + `WeatherForecast.cs`, route `GET /weatherforecast`. | Low |
| OpenAPI | Dev only (Program.cs:140). Fine. | None |
| Docker | **No Dockerfiles exist** for backend, ML or frontend. Compose has only Postgres + Mosquitto. | High (deploy work) |
| Postgres exposure | `"5432:5432"` binds all interfaces (docker-compose.yml:10). Password default `postgres` (line 14). | High on a VM |
| Mosquitto exposure | 1883/9001 bound to `127.0.0.1` (compose:39-40). Auth + ACL on. Good. Default dev passwords in compose and `entrypoint.sh`. | Medium |
| ML model | Needs `torch` and a private `plantml` package via `PYTHONPATH` (plantml_engine.py:73). `.env` points to local paths. No Dockerfile. Not reproducible on a server yet. | High (deploy work) |
| Logging | No key logged. Gemini error body is logged (GeminiAdvisoryClient.cs:110). Scan lat/long and class keys are logged at Info. No user PII since there are no logins. | Low |

---

## 3. Must-do before launch

### 3.1 Rate limiting (backend)

**Why:** nothing stops a script from hammering writes, Gemini, Open-Meteo or the DB.

**Where:** `backend/Program.cs`. Add `builder.Services.AddRateLimiter(...)` near line 25 and `app.UseRateLimiter()` after `UseCors` (line 198). Then add `[EnableRateLimiting("policy")]` on controllers/actions.

**How:** built-in `Microsoft.AspNetCore.RateLimiting`. Partition by client IP (`context.Connection.RemoteIpAddress`). This only works after 3.9 (ForwardedHeaders). Use `RejectionStatusCode = 429`, and in `OnRejected` write a ProblemDetails body and a `Retry-After` header (see section 5).

Suggested policies (starting numbers, tune after testing):

| Policy | Limiter | Limit per IP | Use on |
|---|---|---|---|
| `strict-ai` | sliding window | 5 per 10 min, and 20 per day | `POST advisories/resolve` |
| `strict-write` | fixed window | 30 per minute | scans, parcel/field create, irrigation start/abort, weather ingest |
| `write` | fixed window | 60 per minute | parcel PUT/DELETE, POST spatial/evaluate |
| `read` | sliding window | 240 per minute | all GET |
| global | concurrency 20 per IP | | fallback for everything |

**Route map** (all verified in `backend/Controllers/`; none has auth):

| Route | Method | Writes? | Paid AI? | Policy |
|---|---|---|---|---|
| `/api/v1/advisories/resolve` | POST | yes (cache row) | **Gemini** | `strict-ai` |
| `/api/v1/advisories/{**classKey}` | GET | no | no | `read` |
| `/api/v1/advisories/{**classKey}` | DELETE | yes | indirect | close (3.2) |
| `/api/v1/fields` | GET / POST | POST yes | no | `read` / `strict-write` |
| `/api/v1/fields/{id}` | GET | no | no | `read` |
| `/api/v1/fields/{fieldId}/parcels` | GET | no | no | `read` |
| `/api/v1/parcels` | POST | yes | no | `strict-write` |
| `/api/v1/parcels/{id}` | GET / PUT / DELETE | PUT, DELETE yes | no | `read` / `write` |
| `/api/v1/parcels/{id}/water-budget`, `/irrigation/events`, `/phenology`, `/telemetry`, `/irrigation/status` | GET | no | no | `read` |
| `/api/v1/parcels/{id}/irrigation/evaluate` | POST | yes (schedules event) | no | `write` |
| `/api/v1/irrigation/evaluate` | POST | no | no | `write` |
| `/api/v1/parcels/{id}/irrigate-manual` | POST | yes (+ MQTT) | no | `strict-write` |
| `/api/v1/parcels/{id}/irrigation/{eventId}/abort` | POST | yes (+ MQTT) | no | `strict-write` |
| `/api/v1/scans` | POST / GET | POST yes | no | `strict-write` / `read` |
| `/api/v1/scans/{id}` | GET | no | no | `read` |
| `/api/v1/phenology/crops`, `/kc`, `/curve` | GET | no | no | `read` |
| `/api/v1/spatial/locate-coordinate` | GET / POST | no | no | `read` |
| `/api/v1/spatial/geojson/*` | GET / POST | no | no | remove (3.8) |
| `/api/v1/weather/ingest` | POST | yes (Open-Meteo, all parcels) | no (external API) | close (3.8) |
| `/api/v1/weather/parcels/{id}/ingest` | POST | yes (Open-Meteo) | no (external API) | `strict-write` |
| `/api/v1/weather/parcels/{id}` | GET | no | no | `read` |
| `/api/v1/mqtt/status`, `/mqtt/topics`, `/simulator/status`, `/telemetry/ingestion/status` | GET | no | no | guard (3.8) |
| `/weatherforecast` | GET | no | no | delete (3.8) |
| ML: `/api/v1/classify-leaf` | POST (multipart) | no | no (CPU heavy) | 10/min, 60/hour per IP |
| ML: `/health/live`, `/health/ready`, `/api/v1/health` | GET | no | no | exempt |

Also add a global (all IPs) limiter as a safety net, for example 300 requests per second total, so a botnet cannot flatten the VM.

### 3.2 Cap paid AI calls (Gemini)

**Why:** `AdvisoriesController.ResolveAdvisory` (AdvisoriesController.cs:74) calls Gemini on a cache miss, or always when `force_refresh` is true (line 83). The class-key regex (`^[a-z0-9_]+/[a-z0-9_]+$`, line 27) accepts any pair, so a script can generate unlimited "new" keys. Each miss is a paid call and a new DB row.

**Do:**
1. **Whitelist class keys.** The ML service knows 33 classes (`ml-service/data/disease_advisories.json`). Reject keys not in that set. Simplest: copy the key list into the backend as a static set, or seed `disease_advisories` for all 33 classes (see 3.4) so a miss almost never happens.
2. **Ignore or restrict `force_refresh` in demo mode.** Config flag `Demo:AllowForceRefresh=false`. Return the cached row instead.
3. **Daily global cap.** Count Gemini calls per UTC day (DB table or in-memory counter with a config `Gemini:DailyCallLimit`, suggest 50). When reached, return 503 ProblemDetails with `Title`="AI advisory budget reached", plus a custom `code` field (see 5). Do not call Gemini.
4. **Fall back to the ML service's built-in advisory.** The ML response already carries `agronomic_advisory` for all 33 classes (main.py "Layer 6"). The frontend can show that when the backend returns 503/429, so the demo still looks good.
5. Set a hard budget/quota in Google AI Studio / Cloud as a second guard. Also set `maxOutputTokens` if not already set in the payload.
6. Free text `Crop`/`Condition` go into the prompt (BuildUserPrompt). With a whitelist this is no longer a prompt-injection path. Keep the whitelist.
7. `DELETE /advisories/{**classKey}` (line 202) lets anyone clear the cache and force new paid calls. Disable it in demo mode (return 404/405) or protect it with an admin key header from env.

### 3.3 CORS from configuration

**Where:** Program.cs:17-25. Policy name `AllowLocalhost`, used at line 198.

**Do:** read `Cors:AllowedOrigins` (string array) from config. Env var form: `Cors__AllowedOrigins__0=https://your-domain`. Keep localhost entries only in `appsettings.Development.json`. Rename the policy (`DefaultCors`). Also add `.WithExposedHeaders("Retry-After")` so the browser JS can read it. Also set `AllowedHosts` (appsettings.json:82, now `*`) to the real host name.

**ML service too:** `settings.cors_origins` is a pydantic list read from env `CORS_ORIGINS` as JSON (`.env.example` shows `["http://localhost:5173",...]`). Set it to the production origin. Note `allow_credentials=True` (main.py) is not needed; set it to False.

**Order bug:** the exception middleware (Program.cs:175) is registered before `UseCors` (line 198). Its 400 responses have no CORS headers, so the browser hides the error body. Move `UseCors` above the custom middleware, or replace it with `UseExceptionHandler` after `UseCors`.

### 3.4 Nightly demo reset + seed data (idempotent)

**Why:** visitors will draw junk parcels, start valves, scan images. The site must look clean every morning.

**Do:**
1. Create a demo seed service (`DemoDataSeeder`) that is **idempotent**: fixed GUIDs, "upsert if missing".
2. Seed: demo owner user (the Development seed at Program.cs:152-168 only runs in Development; move it into the seeder), one or two fields, 3-5 parcels with crops and soil profiles, sensor nodes, some weather cache rows, optional sample scans and the 33 advisories.
3. Reset job: a `BackgroundService` (there are already several in `Services/`) that runs at a configured UTC time (`Demo:ResetAtUtc`, e.g. 03:00). Steps: stop/close any active irrigation events, delete everything created by visitors (rows not in the seed set), restore seed rows to original values, re-run the seeder. Run it in one transaction where possible.
4. Prefer a **marker** over a blacklist: add `is_demo_seed` (or keep a fixed list of seed IDs) so reset = "delete all rows not in seed list". Also clear `sensor_telemetry` older than N days and `irrigation_events`, `crop_scans`, `weather_cache` growth.
5. Also run the reset once on startup if the DB is empty.
6. Expose `POST /api/v1/demo/reset` only with an admin key from env (`Demo:AdminKey`), for manual runs. Do not leave it open.
7. Add per-visitor limits on creation so one visitor cannot fill the DB between resets: max parcels per field (e.g. 20), max fields total (e.g. 10), max polygon vertices (e.g. 200), max scans stored per day. Return 409/422 ProblemDetails with a clear message.
8. Note the simulator state (in-memory per-parcel registers, `SoilTelemetrySimulatorWorker`) must be reset too, or it will keep publishing for deleted parcels. `EfCoreSimulatorParcelSource` refreshes every `ParcelRefreshIntervalTicks`. Check it handles deleted parcels.

### 3.5 Production configuration

- **Environment:** run with `ASPNETCORE_ENVIRONMENT=Production`. Today that means no migrations, no seed, no OpenAPI (fine) and **no simulator**.
- **Migrations:** Program.cs:182-184 says "apply out-of-band". For a single VM demo that is extra work. Options: (a) a one-shot container/command `dotnet ef database update` in the deploy script; (b) an opt-in flag `Database:MigrateOnStartup=true` that calls `Migrate()` in Production. Option (b) is the simplest for a demo. Remember the missing migration from PHASE-3-REVIEW 3.2 first, or Production will lack the unique index.
- **Simulator:** the demo needs it. Set `SoilSimulator__Enabled=true` and `SoilSimulator__Password` via env in Production. Fix the 720x clock issue first (Phase 3 review 3.1). Without a simulator, `irrigate-manual` has no sensor feedback.
- **Secrets via env vars only:** `ConnectionStrings__DefaultConnection`, `Gemini__ApiKey` (or `GEMINI_API_KEY`), `Mqtt__Password`, `SoilSimulator__Password`, `Cors__AllowedOrigins__0`. Remove the literal `Password=postgres` from `appsettings.json` and `appsettings.Development.json` (use a placeholder or User Secrets; `UserSecretsId` already exists in the csproj). `.env` is git-ignored (`.gitignore:8-10`), good. Confirm no real key was ever committed: run `git log -p -S"AIza"` once.
- **No default passwords:** `docker-compose.yml` uses `${DB_PASSWORD:-postgres}` (line 14) and `${MQTT_*:-..._dev_pwd}` (lines 33-36). `docker/mosquitto/entrypoint.sh:10-13` has the same fallbacks. Change to `${VAR:?must be set}` for prod so a missing secret fails loudly.
- **MqttOptions validation** does not require a password. Add a check that Production + Enabled needs a non-empty password.
- `AllowedHosts: "*"` -> real host name.

### 3.6 Security headers

Add a small middleware (or NetEscapades.AspNetCore.SecurityHeaders) for API responses: `X-Content-Type-Options: nosniff`, `Referrer-Policy: no-referrer`, `X-Frame-Options: DENY`, `Cross-Origin-Resource-Policy: same-site` (check this does not break the frontend), `Cache-Control: no-store` for write/status endpoints. HSTS: `app.UseHsts()` in non-Development, but only once HTTPS is correct (3.9). The frontend host (Caddy/Nginx/Vercel etc.) should add CSP for the SPA; the API does not need one.

### 3.7 Request size limits

- Kestrel: `builder.WebHost.ConfigureKestrel(o => o.Limits.MaxRequestBodySize = 256 * 1024)` (JSON only; no uploads on the backend). Also `RequestHeadersTimeout`, `MaxConcurrentConnections`.
- Add `[MaxLength]` to `FieldNotes` (CropScanDtos.cs:72, suggest 1000), check `ImageUrl` length and scheme (only `https`), and check `DetectionSource` is from a list.
- Polygon limits: `ValidPolygonAttribute` (Validation/ValidPolygonAttribute.cs) checks a minimum of 4 coordinates but no maximum. Add max (e.g. 500). Also check area limits so a world-sized polygon is rejected.
- List endpoints: `GET /fields` (FieldsController.cs:55) has no paging and includes all parcels. `GET /scans` is clamped to 200 (good). Add a clamp to fields.
- `GET /spatial/geojson/parcels` (SpatialGeoJsonController.cs:191): check it has a limit.

### 3.8 Disable or guard diagnostic and test endpoints; remove template

| Endpoint | Action |
|---|---|
| `GET /weatherforecast` | **Delete** `Controllers/WeatherForecastController.cs` and `WeatherForecast.cs`. |
| `/api/v1/spatial/geojson/*` (`echo-feature`, `deserialize-*`, `sample-*`) | These look like test helpers (SpatialGeoJsonController.cs:30-191). Remove or put behind `IsDevelopment()`. Keep `parcels` only if the frontend uses it (check). |
| `GET /api/v1/mqtt/status`, `/mqtt/topics` | Dev-only, or admin key. `status` still returns `LastError` and `ClientId` outside Development (MqttController.cs:40-66). |
| `GET /api/v1/simulator/status` | Currently returns the simulator clock and counters; redacts parcel list outside Development. Keep only if the frontend needs it; otherwise dev-only. |
| `GET /api/v1/telemetry/ingestion/status` | Already zeroed outside Development. Dev-only is cleaner. |
| `POST /api/v1/weather/ingest` | Triggers Open-Meteo calls for **all** parcels (WeatherController.cs:34). It has a lock but is public. Disable in demo (the background job does this daily), or admin key. |
| `POST /api/v1/weather/parcels/{id}/ingest` | Public, no lock (WeatherController.cs:68). Open-Meteo free tier has daily limits. Put on `strict-write` or admin key. |
| `DELETE /advisories/{**classKey}` | See 3.2. |

Use a simple admin-key filter (`X-Admin-Key` from env) for anything you keep for yourself. Do not add a full login system.

### 3.9 HTTPS and reverse proxy

**Where:** Program.cs:200 `UseHttpsRedirection()`. There is no `UseForwardedHeaders`.

**Do:**
- Terminate TLS at a reverse proxy (Caddy is the least work: automatic certificates). Backend and ML run on plain HTTP inside the Docker network.
- Add at the **top** of the pipeline: `builder.Services.Configure<ForwardedHeadersOptions>(o => { o.ForwardedHeaders = XForwardedFor | XForwardedProto; o.KnownNetworks.Clear(); o.KnownProxies.Clear(); })` plus `app.UseForwardedHeaders()`. In a Docker bridge network the proxy IP is not fixed, so either set `KnownNetworks` to the Docker subnet, or clear them and make sure the backend port is **not** published to the internet (only the proxy can reach it). If the backend is directly reachable, clients can spoof `X-Forwarded-For` and bypass the per-IP limit.
- Remove `UseHttpsRedirection()` in the container (the proxy does the redirect), or keep it only when an https port is configured. Otherwise you get "Failed to determine the https port" warnings.
- Add `UseHsts()` outside Development, or set HSTS at the proxy.
- ML service: run uvicorn with `--proxy-headers --forwarded-allow-ips=<proxy>` so its limiter sees real IPs.
- Both services need to be reachable by the browser (the frontend calls ML directly with `VITE_ML_SERVICE_URL`). Use two subdomains, e.g. `api.<domain>` and `ml.<domain>`, or one domain with path routing (`/api/*` -> backend, `/ml/*` -> ML). Path routing avoids CORS entirely. Tell the frontend dev which one you pick (section 5).

### 3.10 Health checks

Add `builder.Services.AddHealthChecks().AddNpgSql(...)` (package `AspNetCore.HealthChecks.NpgSql`) or a simple `DbContext` check, and map:
- `GET /health/live` (no checks, 200)
- `GET /health/ready` (DB reachable; MQTT status as "degraded", not "unhealthy", so a broker blip does not restart the API)

Exempt these from rate limiting. Use them in compose `healthcheck:` and `depends_on: condition: service_healthy`. ML already has `/health/live` and `/health/ready` (503 until the model loads).

### 3.11 ML service limits and rate limiting

**Verified in `ml-service/main.py` and `config.py`:**
- Good: model loaded once in lifespan, 503 `model_unavailable` if not loaded, MIME allow-list, 10 MB cap (checks `file.size`, then reads `max+1`), pixel cap 40M, inference in a thread executor, generic 500 handler, health endpoints, CORS limited to GET/POST.
- Bad: no rate limit. Inference is CPU heavy and runs in the default thread pool, so a few parallel requests will queue up and make the site look dead.
- The size check happens after Starlette has spooled the upload. A 2 GB body is still received. Put a body limit at the proxy (`request_body max_size 11MB` in Caddy, `client_max_body_size 11m` in Nginx).
- `file.content_type` is the client-declared header. Pillow decode is the real check (done). Fine.
- `crop_hint` is a free-text form field; cap its length (e.g. 40 chars) and reject unknown values.

**Do:**
1. Add `slowapi` (or a small in-memory limiter dependency) to the ML service: suggest 10 scans per minute and 60 per hour per IP on `/api/v1/classify-leaf`. Return 429 with the **same JSON shape** as the backend (section 5). Or enforce it at the proxy (Caddy `rate_limit` plugin / Nginx `limit_req`) and keep the app simple. Proxy-level limiting also covers both services with one config.
2. Limit concurrency: a global semaphore (e.g. 2 concurrent inferences). Return 503 + `Retry-After` when full, rather than queuing forever.
3. Set `ML_DEBUG=false` (default false in config.py). `uvicorn.run(..., reload=True)` in `__main__` is dev only; in production run `uvicorn main:app --host 0.0.0.0 --port 8000 --workers 1` (one worker, because each worker loads the model).
4. Add `/docs` and `/openapi.json` control: `FastAPI(docs_url=None, redoc_url=None, openapi_url=None)` in prod, or leave on if you want employers to see them.
5. **Deployability:** `plantml` is a private package, torch is needed, and `ml-service/.env` holds local filesystem paths (`PLANTML_SYSTEM`, `PLANTML_RUNS_DIR`). Write a `ml-service/Dockerfile` that installs CPU torch, copies the model artifacts, and sets those env vars. Check model file size and licence for hosting. If the weights cannot be shipped, the live demo has no scan feature. This is the biggest unknown; check it first.
6. Log lines contain label/confidence only, no image data. Good.

### 3.12 Docker and deployment files

- **Create Dockerfiles** for `backend` (multi-stage `mcr.microsoft.com/dotnet/sdk:10.0` -> `aspnet:10.0`; the aspnet image can run as non-root with `USER $APP_UID`), `ml-service` (python slim, non-root user), and optionally `frontend` (static build served by the proxy).
- Pin images by version (compose already uses `postgis/postgis:16-3.4`, `eclipse-mosquitto:2.0`; good). Pin Caddy/Nginx too.
- Compose: do **not** publish Postgres. Change `"5432:5432"` (docker-compose.yml:10) to `127.0.0.1:5432:5432` or remove it. Mosquitto is already loopback-only; in prod you can drop host publishing entirely (backend reaches it by service name `mosquitto`). Then set `Mqtt__Host=mosquitto`, `SoilSimulator__MqttHost=mosquitto` (base config has `127.0.0.1`, appsettings.json:20 and 36).
- Mosquitto note: `entrypoint.sh` runs as root to `chown`, then runs mosquitto. It drops privileges itself. Acceptable.
- One reasonable layout for a single VM: `docker compose` with `caddy`, `backend`, `ml-service`, `postgres`, `mosquitto`, frontend files in Caddy. Other hosting options exist (a PaaS for backend + managed Postgres with PostGIS), but MQTT and the ML model make a single VM the simplest. Your call.
- Run with `restart: unless-stopped` and set memory limits on `ml-service`.

---

## 4. Should-do (nice to have)

1. Structured JSON logging (`AddJsonConsole`) and a request log with IP, route, status, duration. Helps you see abuse.
2. `AddProblemDetails()` + `UseExceptionHandler()` so every 500 returns a ProblemDetails with a `traceId`, without exception text. Replace the custom middleware. Stop returning `ex.Message` and raw Postgres messages (Program.cs:190, FieldsController.cs:127).
3. Block bad Postgres roles: run the app with a non-superuser DB role (migrations use another role).
4. Response caching for read-only data: `phenology/crops`, `phenology/curve`, `phenology/kc`, weather. `ResponseCache` or `OutputCache` with 60 s.
5. A public `GET /api/v1/demo/status` (see section 5) showing: demo mode on, next reset time, Gemini calls left today.
6. Automated test for the rate limiter (the `tests/` project exists) and for the Gemini cap.
7. Database backups are not needed for a demo, but keep a `pg_dump` of the seeded state to restore quickly.
8. Cloudflare (free) in front: bot protection and a second layer of rate limiting. If you do this, trust `CF-Connecting-IP` instead of `X-Forwarded-For`.
9. Turnstile/CAPTCHA on the scan button if abuse happens. Not needed at first.
10. Dependabot/`dotnet list package --vulnerable` and `pip-audit` once before launch.
11. Remove `__pycache__` folders at repo root and in `ml-service/` from the repo if tracked.

---

## 5. Frontend contract (what the backend dev will provide)

Please agree on and keep these stable. The frontend dev will code against them.

**5.1 Rate limit response (HTTP 429), backend and ML service, same shape**
```
HTTP/1.1 429 Too Many Requests
Retry-After: 37                      (seconds, integer)
Content-Type: application/problem+json

{
  "type": "https://httpstatuses.com/429",
  "title": "Too many requests",
  "status": 429,
  "detail": "Rate limit reached. Try again in 37 seconds.",
  "code": "rate_limited",
  "policy": "strict-ai",
  "retryAfterSeconds": 37
}
```
`Access-Control-Expose-Headers: Retry-After` must be set so JS can read the header. The body field `retryAfterSeconds` is the fallback.

Note: the ML service currently returns `{ "error": "...", "message": "..." }` (main.py), the backend returns ProblemDetails. Frontend must handle both until aligned. Suggestion: make ML 429/503 use the ProblemDetails shape above plus keep `error`.

**5.2 AI budget reached (HTTP 503)** from `POST /advisories/resolve`: ProblemDetails with `"code": "ai_budget_exhausted"`. Frontend should then show the ML service's built-in `agronomic_advisory` (already in the classify response) and a short note.

**5.3 Demo limits (HTTP 409 or 422)**: ProblemDetails with `"code"` one of `max_parcels_reached`, `max_fields_reached`, `polygon_too_complex`, `polygon_too_large`. `detail` is human-readable and safe to display.

**5.4 CORS:** the backend dev tells the frontend dev the final origins: web origin, API base URL, ML base URL (or the path-routing prefix). Env vars: `VITE_API_BASE_URL`, `VITE_ML_SERVICE_URL`. Today frontend `.env.example` default is `http://localhost:5051` for the API (frontend/.env.example:90).

**5.5 Proposed new endpoint `GET /api/v1/demo/status`** (public, `read` policy, no secrets):
```
{ "demoMode": true, "nextResetUtc": "2026-12-02T03:00:00Z",
  "aiCallsRemainingToday": 31, "limits": { "maxParcelsPerField": 20, "maxPolygonVertices": 200 } }
```
Frontend can show "Demo resets nightly at 03:00 UTC" and disable the AI button when `aiCallsRemainingToday` is 0.

**5.6 Seed IDs:** publish the fixed IDs of the demo owner, field(s) and parcels (a short list in this folder or the README) so the frontend can deep-link and so `ownerId` is known for `POST /fields` (the create call requires an existing `OwnerId`, FieldsController.cs:99).

**5.7 Reset behaviour:** after a reset, IDs of visitor-created objects become 404. Frontend should treat 404 on a parcel/field it holds as "demo was reset" and go back to the seeded view.

**5.8 Scans:** the frontend does not call `POST /api/v1/scans` today (grep of `frontend/src`: only `classify-leaf` and `advisories/resolve`). Nothing in the backend writes `model_inferences`, so `POST /scans` can never succeed with a real inference id (ScansController.cs:61). Either hide/disable `POST /scans` for the demo, or decide how scans are stored. Tell the frontend dev which.

**5.9 Removed endpoints:** `/weatherforecast`, spatial geojson test helpers, and any status endpoint you make dev-only. Frontend dev should confirm it does not call them.

---

## 6. Checklist

Rate limits and cost
- [ ] `AddRateLimiter` with policies `strict-ai`, `strict-write`, `write`, `read`, global
- [ ] 429 body is ProblemDetails with `Retry-After`, `code`, `retryAfterSeconds`
- [ ] `Retry-After` exposed in CORS
- [ ] Gemini: class-key whitelist, `force_refresh` off, daily cap, `DELETE advisories` closed
- [ ] ML service rate limit + concurrency cap + proxy body limit
- [ ] Google-side budget/quota set

Config and secrets
- [ ] CORS origins from config; localhost only in Development file
- [ ] `AllowedHosts` set
- [ ] No real secret in repo or git history (`GEMINI_API_KEY`, DB, MQTT)
- [ ] `${VAR:?}` for DB/MQTT passwords in compose and `entrypoint.sh`
- [ ] Production env vars documented (`ConnectionStrings__DefaultConnection`, `Gemini__ApiKey`, `Mqtt__*`, `SoilSimulator__*`, `Cors__AllowedOrigins__0`, `Demo__*`)

Data
- [ ] Migrations strategy chosen (flag or deploy step); missing migration from Phase 3 added
- [ ] Idempotent demo seeder (owner, fields, parcels, crops, soil, advisories)
- [ ] Nightly reset job + manual admin-key reset; simulator state reset too
- [ ] Per-visitor caps (fields, parcels, vertices, notes length)
- [ ] Simulator enabled in Production and clock issue fixed

Hardening
- [ ] Security headers middleware
- [ ] Kestrel body limit, `FieldNotes` max length, polygon max vertices, fields list clamp
- [ ] `UseCors` before custom exception middleware (or `UseExceptionHandler`); no `ex.Message` leaks
- [ ] Diagnostic/test endpoints removed or guarded; `WeatherForecastController` deleted
- [ ] Weather ingest endpoints closed or limited

Infra
- [ ] Dockerfiles: backend, ml-service (non-root, pinned)
- [ ] ML model/weights deployable and licence checked
- [ ] Reverse proxy with TLS; `UseForwardedHeaders`; backend port not public
- [ ] Postgres not published (or loopback only); Mosquitto not public
- [ ] `/health/live` and `/health/ready` on backend; compose health checks
- [ ] uvicorn without `reload`, one worker, `--proxy-headers`

Handoff
- [ ] Section 5 contract agreed with the frontend dev (429/503/409 bodies, `/demo/status`, origins, seed IDs, scans decision)
