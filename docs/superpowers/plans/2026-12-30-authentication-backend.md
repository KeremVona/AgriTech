# Authentication Backend Implementation Plan

> **For agentic workers:** REQUIRED SUB-SKILL: Use superpowers:subagent-driven-development (recommended) or superpowers:executing-plans to implement this plan task-by-task. Steps use checkbox (`- [ ]`) syntax for tracking.

**Goal:** Add accounts to the API and make every route return only the signed-in user's data.

**Architecture:** ASP.NET Core Identity on the existing `users` table, with a session cookie. A fallback policy closes every route by default. Ownership is checked in controllers and one filter, so background workers still see all parcels.

**Tech Stack:** .NET 10, ASP.NET Core Identity, EF Core 10, PostgreSQL 16 + PostGIS, xUnit.

**Spec:** `docs/superpowers/specs/2026-12-30-authentication-design.md`. Sections (§) below refer to it.

## Global Constraints

- Start from the newest `origin/main`. Finish with a pull request; a teammate reviews it before it is merged.
- Work in `backend/` and `tests/`, plus the two documents named in Task 6. Branch: `feat/api-auth`.
- The auth tests need PostgreSQL running: `docker compose up -d postgres`.
- New packages, only these: `Microsoft.AspNetCore.Identity.EntityFrameworkCore` 10.0.x (API); `Microsoft.AspNetCore.Mvc.Testing` 10.0.x (tests).
- Route bodies, status codes and `code` values are exactly those in §6.
- Another user's resource gives 404, never 403.
- Do not add a global EF query filter for ownership.
- Existing tests build controllers with `new`. Keep existing constructor signatures.
- After every task, both test projects pass: `dotnet test tests/AgriTech.Api.Tests` and `dotnet test tests/AgriTech.Api.AdvisoryTests`.

## Review Focus

1. **Two sign-ups with the same email at once** → one 201 and one 409, never a 500. Task 2.
2. **Same email in different letter case** → treated as one account. Task 2.
3. **A scan inside two owners' overlapping fields** → linked to the caller's parcel, never the other owner's. Task 4.
4. **Deleting an account while a valve is open** → 409, so the valve is not left open with no record. Task 5.
5. **A new route added later without thinking about login** → closed, and a test fails if it is made public by accident. Task 3.

---

### Task 0: Add the missing irrigation index migration

**Files:** Create `backend/Data/Migrations/*_AddOneActiveIrrigationIndex.cs`

- [ ] **Step 1:** From `backend/`, run `dotnet ef migrations add AddOneActiveIrrigationIndex`.
- [ ] **Step 2:** Open the migration. Expected: it creates `uq_irrigation_events_one_active_per_parcel` with filter `status = 'IN_PROGRESS'`. If it contains anything else, stop and find out why before continuing.
- [ ] **Step 3:** Start the API. Expected: the index is listed by `\d irrigation_events` in psql.
- [ ] **Step 4:** Commit: `fix(backend): add the one-active-run index migration`

### Task 1: Identity on the users table

**Files:**
- Modify: `backend/AgriTech.Api.csproj`, `backend/Models/User.cs`, `backend/Data/AgriTechDbContext.cs`, `backend/Program.cs`, `backend/appsettings.Development.json`
- Create: `backend/Data/Migrations/*_AddIdentity.cs`, `tests/AgriTech.Api.Tests/Auth/AuthApiFactory.cs`, `tests/AgriTech.Api.Tests/Auth/IdentityModelTests.cs`

**Interfaces:**
- Produces: `class User : IdentityUser<Guid>` keeping `FullName`, `Role`, `IsActive`, `MadeAt`, `UpdatedAt` and its collections; `AgriTechDbContext : IdentityUserContext<User, Guid>`.
- Produces: `AuthApiFactory : WebApplicationFactory<Program>` with `Task<HttpClient> SignedInClientAsync(string email)` and `HttpClient AnonymousClient()`. `SignedInClientAsync` is completed in Task 2.

- [ ] **Step 1:** Create `AuthApiFactory`. Environment `Development`; database `agritech_auth_test`, deleted and migrated once per run; `Mqtt:Enabled`, `SoilSimulator:Enabled`, `WeatherIngestion:Enabled`, `TelemetryIngestion:Enabled` and `TelemetryIngestion:ValveActuatorEnabled` all `false`.
- [ ] **Step 2:** Write the failing tests:

```csharp
[Fact] public async Task Password_is_hashed_and_verifies()
// CreateAsync(user, "correct horse battery") succeeds;
// Assert.NotEqual("correct horse battery", user.PasswordHash);
// Assert.True(await users.CheckPasswordAsync(user, "correct horse battery"));

[Fact] public async Task Nine_character_password_is_rejected()
// CreateAsync(user, "123456789").Succeeded == false

[Fact] public async Task Ten_lowercase_letters_are_accepted()
// CreateAsync(user, "abcdefghij").Succeeded == true
```

- [ ] **Step 3:** Run `dotnet test tests/AgriTech.Api.Tests --filter Auth`. Expected: does not compile.
- [ ] **Step 4:** Change the model. Remove `Id`, `Email` and `PhoneNumber` from `User`, as the base class has them; keep new IDs coming from `Guid.NewGuid()`. Call `base.OnModelCreating` first, then the existing `users` mapping. Map new columns in snake_case. Name the extra tables `user_claims`, `user_logins`, `user_tokens`. `UserName` always equals `Email`.
- [ ] **Step 5:** Register `AddIdentityCore<User>()` with EF stores, `AddSignInManager()` and default token providers. Options: length 10, all composition rules off, unique email on, 5 failures, 5 minute lockout.
- [ ] **Step 6:** Add migration `AddIdentity`. In `Up`, for existing rows set `user_name = email`, `normalized_email` and `normalized_user_name` to `upper(email)`, and new `security_stamp` and `concurrency_stamp` values, before creating the unique index on `normalized_user_name`. Every new NOT NULL column keeps a database default (`false` or `0`), because three `verify_spatial_*.ps1` scripts insert users with plain SQL.
- [ ] **Step 7:** Change the Development seed so the dev owner also gets a password from `DevOwner:Password` when it has none. Set it to `dev-owner-password` in `appsettings.Development.json` only. Keep its ID `a0000000-0000-0000-0000-000000000001`. Also seed `dev-admin@agritech.local`, role `ADMIN`, with the same password, in Development only.
- [ ] **Step 8:** Run the tests. Expected: PASS. Also start the API against an existing dev database. Expected: the migration applies and old fields are still there.
- [ ] **Step 9:** Commit: `feat(backend): store passwords with ASP.NET Core Identity`

### Task 2: Session cookie and auth routes

**Files:**
- Create: `backend/Controllers/AuthController.cs`, `backend/Models/DTOs/AuthDtos.cs`, `backend/Extensions/AuthExtensions.cs`, `tests/AgriTech.Api.Tests/Auth/AuthControllerTests.cs`
- Modify: `backend/Program.cs`, `backend/appsettings.json`, `backend/appsettings.Development.json`

**Interfaces:**
- Produces: `IServiceCollection AddAgriTechAuth(this IServiceCollection, IConfiguration, IHostEnvironment)`; `Guid GetUserId(this ClaimsPrincipal)`; policy name constant `AuthPolicies.Admin = "Admin"`; rate limit names `"auth"` and `"ai"`.
- Produces: `SessionUserDto(Guid Id, string Email, string FullName, string Role)`, `SessionResponse(SessionUserDto? User)`, `RegisterRequest`, `LoginRequest`, `ChangePasswordRequest`, `DeleteAccountRequest`.

- [ ] **Step 1:** Write the failing tests in `AuthControllerTests`:

| Test | Assertion |
|---|---|
| `Session_when_signed_out` | 200, `user` is null |
| `Register_signs_in` | 201; next `session` returns the email; role `FARM_OWNER` |
| `Register_ignores_role` | body has `"role":"ADMIN"`; result role is `FARM_OWNER` |
| `Register_same_email_other_case` | `A@x.com` after `a@x.com` → 409 `email_taken` |
| `Register_twice_at_once` | two parallel calls → one 201, one 409 |
| `Register_short_password` | 400 with `errors.password` |
| `Login_wrong_password_and_unknown_email_match` | both 401 with equal `detail` and `code` |
| `Login_inactive_user` | 401 `invalid_credentials` |
| `Login_locks_after_five` | five wrong, then the right password → 401 |
| `Cookie_flags` | `Set-Cookie` has `httponly` and `samesite=lax`; in Production also `secure` |
| `Logout_ends_session` | 204; next `session` has null user; second logout is 204 |
| `Foreign_origin_is_rejected` | POST with `Origin: https://evil.example` → 403 `origin_not_allowed` |
| `Allowed_origin_has_cors_headers` | response has the exact origin and `Access-Control-Allow-Credentials: true` |

- [ ] **Step 2:** Run them. Expected: FAIL with 404.
- [ ] **Step 3:** Implement `AddAgriTechAuth`: Identity cookie as the default scheme, with §7 cookie settings; 401 and 403 as ProblemDetails with `not_signed_in` and `forbidden`, never a redirect; security stamp check every 5 minutes; the two rate limiters. The `auth` limiter reads its permit limit from `RateLimits:AuthPerMinute` (default 10) so tests can raise it. On sign-in, add the role claim from `User.Role`.
- [ ] **Step 4:** Implement `AuthController` for the first four routes in §6. Check `IsActive` before signing in. Use `lockoutOnFailure: true` and a persistent cookie. Turn a unique-index `DbUpdateException` into 409 `email_taken`.
- [ ] **Step 5:** Replace the `AllowLocalhost` CORS policy with one that reads `Cors:AllowedOrigins`, allows credentials and exposes `Retry-After`. Put the localhost origins in the Development file only.
- [ ] **Step 6:** Set this pipeline order: CORS, existing exception handler, HTTPS redirect, origin check, authentication, rate limiter, authorization, controllers. CORS must be first so error responses can be read by the browser.
- [ ] **Step 7:** Add `Eleventh_login_in_a_minute_is_429` with the default limit. Assert `Retry-After` and code `rate_limited`.
- [ ] **Step 8:** Run all tests. Expected: PASS.
- [ ] **Step 9:** Commit: `feat(backend): add sign up, sign in and sign out`

### Task 3: Close every route by default

**Files:**
- Modify: `backend/Extensions/AuthExtensions.cs`; the Advisories, Phenology, Weather, Mqtt, Simulator and ValveActuator controllers; the `verify_*.ps1` scripts listed in Step 4
- Delete: `backend/Controllers/WeatherForecastController.cs`, `backend/WeatherForecast.cs`
- Create: `tests/AgriTech.Api.Tests/Auth/RouteAccessTests.cs`, `backend/scripts/_sign_in.ps1`

**Interfaces:**
- Consumes: `AuthPolicies.Admin`, `AuthApiFactory`.
- Produces: `_sign_in.ps1 -BaseUrl <url> [-Email dev-owner@agritech.local]`, which returns a `WebRequestSession`. `Invoke-RestMethod` takes it as `-WebSession`; scripts built on `HttpWebRequest` set `$req.CookieContainer = $session.Cookies`.

- [ ] **Step 1:** Write the failing tests:

```csharp
[Fact] public void Only_listed_routes_are_public()
// Read EndpointDataSource; collect "METHOD route" for endpoints with IAllowAnonymous.
// Assert the set equals the Public row in §7, plus the OpenAPI route in Development.

[Fact] public async Task Private_route_without_session_is_401()
// GET /api/v1/fields -> 401, code "not_signed_in", no Location header

[Fact] public async Task Maintenance_route_as_farm_owner_is_403()
// POST /api/v1/weather/ingest -> 403, code "forbidden"

[Fact] public async Task Force_refresh_as_farm_owner_is_403()
// POST /api/v1/advisories/resolve with "force_refresh": true -> 403
```

- [ ] **Step 2:** Run them. Expected: FAIL.
- [ ] **Step 3:** Set `FallbackPolicy` to require a signed-in user. Add `[AllowAnonymous]` and the Admin policy following the §7 table. Add the `ai` limiter to `advisories/resolve`. In that action, check the admin role only when `ForceRefresh` is true, and allow it when `HttpContext` is null, because existing unit tests call it without one.
- [ ] **Step 4:** Delete the template controller. Add sign-in to every script that calls the API:
  - As the dev owner: `verify_advisories_cache`, `verify_crop_phenology`, `verify_field_parcel_crud`, `verify_geojson_serialization`, `verify_irrigation_engine`, `verify_spatial_reverse_lookup`.
  - As the dev admin, for their status or bulk calls: `verify_mqtt_broker`, `verify_open_meteo_client`, `verify_soil_simulator`, `verify_valve_actuator`. Their field and parcel calls must use one account throughout, or Task 4 will answer 404.
- [ ] **Step 5:** Run both test projects and these ten scripts. Expected: PASS. If a script already failed before this task, write that down instead of fixing it here.
- [ ] **Step 6:** Commit: `feat(backend): require sign-in on every route by default`

### Task 4: Own data only

**Files:**
- Create: `backend/Extensions/OwnershipExtensions.cs`, `backend/Validation/RequireOwnedParcelAttribute.cs`, `tests/AgriTech.Api.Tests/Auth/OwnershipTests.cs`
- Modify: the Fields, Parcels, Scans, Spatial, SpatialGeoJson, Irrigation, Phenology, ValveActuator and Weather controllers; `backend/Models/DTOs/FieldDtos.cs`, `backend/Models/DTOs/CropScanDtos.cs`

**Interfaces:**
- Produces: `IQueryable<Field> OwnedBy(this IQueryable<Field>, Guid userId)`, the same for `Parcel` (through `Field.OwnerId`), and for `CropScan` (uploader is the user, or its parcel is owned by the user).
- Produces: `[RequireOwnedParcel]`, an async filter that reads the `parcelId` route value and returns the 404 body before the action runs. Being an attribute, it leaves constructors unchanged.

- [ ] **Step 1:** Write the failing tests. Two users, A and B, each with one field and one parcel at the **same place**.
  - A theory over every route in §7's "own data only" row that takes an ID: A calls it with B's ID → 404. Afterwards, B's rows are unchanged.
  - `Lists_contain_only_own_rows`: `fields`, `scans` and `spatial/geojson/parcels`.
  - `Create_field_ignores_owner_id`: A sends B's ID → the field belongs to A.
  - `Create_parcel_in_other_users_field` → 404.
  - `Scan_in_overlapping_fields_uses_own_parcel`: A posts a point inside both → `parcel_id` is A's.
  - `Scan_with_other_users_parcel_id` → 404.
  - `Abort_with_own_parcel_and_other_users_event` → 404.
  - `Sixth_field_is_409`: code `max_fields_reached`. `Fifty_first_parcel_is_409`: code `max_parcels_reached`.
- [ ] **Step 2:** Run them. Expected: FAIL, because B's data is returned.
- [ ] **Step 3:** Use `OwnedBy(User.GetUserId())` in the Fields, Parcels, Scans, Spatial and SpatialGeoJson queries, including `DeleteParcel`, which uses `FindAsync` today. Order the parcel feed by `MadeAt`, then `Id`.
- [ ] **Step 4:** Remove the `ownerId` query parameter from `GET /fields`. Make `CreateFieldRequest.OwnerId` optional and unused, and do the same for `UploadedByUserId`. Keep both in the response DTOs.
- [ ] **Step 5:** Replace both uses of `LocateParcelByCoordinateAsync` with a query on `Parcels.OwnedBy(...)` where `BoundaryGeom.Covers(point)`. Leave the database function in place, because `verify_spatial_procedures.ps1` tests it.
- [ ] **Step 6:** Put `[RequireOwnedParcel]` on every action with a `parcelId` in the Irrigation, Phenology, ValveActuator and Weather controllers.
- [ ] **Step 7:** Run all tests and the ten scripts from Task 3. Expected: PASS. Scripts may still send `owner_id`; it is ignored.
- [ ] **Step 8:** Commit: `feat(backend): limit fields, parcels and watering to their owner`

### Task 5: Change, reset and delete

**Files:**
- Create: `backend/Services/PasswordResetCommand.cs`
- Modify: `backend/Program.cs`, `backend/Controllers/AuthController.cs`, `tests/AgriTech.Api.Tests/Auth/AuthControllerTests.cs`

**Interfaces:**
- Produces: `static Task<int> PasswordResetCommand.RunAsync(IServiceProvider services, string email, TextWriter output)`. Exit code 0 on success, 1 when the email is unknown.

- [ ] **Step 1:** Write the failing tests:
  - `Change_password_wrong_current` → 400 `invalid_password`; the old password still works.
  - `Change_password_too_short` → 400 with `errors.newPassword`.
  - `Change_password_works` → 204; the old password gives 401, the new one 200; the session that made the change is still signed in.
  - `Reset_command_sets_temporary_password` → exit code 0; the printed password signs in; the old one does not; a locked account is unlocked.
  - `Reset_command_unknown_email` → exit code 1 and no password printed.
  - `Delete_account_wrong_password` → 400 `invalid_password`; the user still exists.
  - `Delete_account_with_active_run` (an event `PENDING` or `IN_PROGRESS`) → 409 `active_irrigation`; the user still exists.
  - `Delete_account_removes_data` → 204; the user's fields, parcels and uploaded scans are gone; another user's rows remain; the old cookie gives a null session.
- [ ] **Step 2:** Run them. Expected: FAIL with 404.
- [ ] **Step 3:** Implement `POST change-password` with `ChangePasswordAsync`, then refresh this session's cookie. Apply the `auth` limiter.
- [ ] **Step 4:** Implement the reset command (spec §10). When the first program argument is `reset-password`, `Program.cs` runs it after `Build()` and exits without starting the web server or background workers. It creates a random 16-character password, sets it with a reset token, clears the lockout, and prints it once. It never goes to the log.
- [ ] **Step 5:** Implement `POST delete-account` in one transaction. Delete the user's scans first, because the foreign key would only clear their owner. Then delete the user; fields and parcels cascade. Clear the cookie. Apply the `auth` limiter.
- [ ] **Step 6:** Run all tests. Expected: PASS.
- [ ] **Step 7:** Commit: `feat(backend): change, reset and delete accounts`

### Task 6: Hosting settings and documentation

**Files:** Modify `backend/Program.cs`, `backend/appsettings.json`, `backend/README.md`, `PROJECT_DETAILS/Database Design/COMPLETE_DATABASE_SCHEMA.md`, `PROJECT_DETAILS/Reports/Launch/BACKEND-PRODUCTION-BRIEF.md`

- [ ] **Step 1:** Write the failing test `Forwarded_ip_is_used_only_from_known_proxy`: with a trusted proxy, two `X-Forwarded-For` addresses get separate login limits; from an unknown proxy the header is ignored.
- [ ] **Step 2:** Add forwarded headers as the first middleware. Trusted networks come from `Proxy:KnownNetworks`, empty by default. Save data protection keys to `DataProtection:KeysPath` when it is set; in Production, fail at startup if it is missing. Also fail in Production when `Cors:AllowedOrigins` is empty. Do both checks with `ValidateOnStart`, as the MQTT options do, not while services are being registered: `dotnet ef` and the migration bundle build the host without these settings and must keep working. Give the Production case of the `Cookie_flags` test both settings.
- [ ] **Step 3:** Document: the auth routes, the dev account, the password reset steps from spec §10, how to make an admin, how to disable a user (§7), and every new setting. Update the `users` table in the schema document. Add a note to the launch brief that this design replaces its "no login" decision.
- [ ] **Step 4:** Run everything. Expected: PASS.
- [ ] **Step 5:** Commit: `docs(backend): document accounts and hosting settings`

## Not in this plan

Hosting, TLS and DNS are in the launch brief, sections 3.5, 3.9 and 3.12. Prepared container files already exist outside this repository (spec §9). They must be done before the API goes online (§9).
