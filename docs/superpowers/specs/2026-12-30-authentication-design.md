# Authentication: design

**Status:** design approved by Kerem on 2026-12-30. The backend teammate still has to agree to §6 and §9. Nothing is built.
**Checked against:** `main` after the frontend refactor (`0334f6c`), reading code only. No API server was run.
**Plans:** [backend](../plans/2026-12-30-authentication-backend.md) · [frontend](../plans/2026-12-30-authentication-frontend.md)

---

## 1. Why

The deploy workflow says it directly: "The API has no login yet, so it is not online." Every route is open, so anyone could read, edit or delete any parcel and start any valve. The hosted site therefore runs on sample data.

**Success looks like this:**

- A visitor can still try everything without an account, as today.
- A person who signs up gets their own fields, parcels and watering, saved on the server.
- Nobody can see or change another person's data, even by guessing an ID.

### Decision this changes

`PROJECT_DETAILS/Reports/Launch/BACKEND-PRODUCTION-BRIEF.md` was written for a site with no login, and says "Do not add a full login system". This design replaces that point. The brief's other work (CORS, proxy, secrets, Docker) is still needed before the API goes online; see §9.

## 2. Decisions

| # | Decision | Status |
|---|---|---|
| D1 | Email and password accounts in our own database. Anyone can sign up. | Agreed |
| D2 | ASP.NET Core Identity with a **session cookie**, not a JWT | Agreed |
| D3 | Signed out = demo on sample data. Signed in = real API. | Agreed |
| D4 | A user sees only their own data. No sharing between users. | Agreed |
| D5 | No password reset by email in version 1. The team resets it by hand, see §10. | Agreed |
| D6 | The ML service stays public, with no sign-up | Agreed |

### Why a cookie

| Option | For | Against |
|---|---|---|
| **Identity + cookie (chosen)** | The `users` table exists. Page scripts cannot read the cookie. Sign-out works at once. Password hashing and lockout are built in. Works offline for the project defence. | Web and API must share a parent domain. They do: `sagrim.com` and `api.sagrim.com`. |
| JWT made by our API | Common for mobile apps | We would have to build refresh, storage and revocation. A token in `localStorage` can be stolen by any injected script. |
| Hosted login (Auth0, Clerk, Supabase) | Email reset and Google login ready-made | A second user store to keep in step with `users`, personal data at another company (KVKK), and no login if the internet fails during the defence. |

Google sign-in can be added to Identity later without redoing this work.

## 3. What exists today

| Area | Finding |
|---|---|
| Users | `users` table and `User` model exist with email, name, role and active flag. No password column. |
| Ownership | `fields.owner_id` exists. Parcels, telemetry, weather and watering all hang from a field, so **no ownership columns need adding**. |
| Trust problem | `POST /fields` takes `owner_id`, and `POST /scans` takes the uploader ID, from the request body. Anyone can claim to be anyone. |
| Valve | `ValveActuatorController.TryGetAuthenticatedUserId()` already reads the signed-in user. It starts working once login exists. |
| Parcel feed | `GET /spatial/geojson/parcels` returns the first 100 parcels of **all** owners, unordered. |
| Point lookup | `fn_locate_parcel_by_coordinate` searches all owners. It is used by `locate-coordinate` and by `POST /scans`. |
| Overlap check | Already limited to one field, so two owners cannot block each other. No change. |
| Frontend | 401 and 403 are already treated as real errors, not as "use sample data". Good base. |
| Missing screen | **The web app cannot create a field.** Drawing needs a `fieldId`, and the field list is built from loaded parcels. A new account would be stuck on an empty map. |
| Migration gap | The `uq_irrigation_events_one_active_per_parcel` index is in the model but in no migration (Phase 3 review §3.2). It would leak into the auth migration. |
| Privacy page | States "No accounts, no login" and "We do not set cookies". Both become false. |

## 4. Scope

**In:** sign up, sign in, sign out, change password, delete account, password reset by the team, per-user data, field creation in the web app, admin-only maintenance routes, sign-in rate limits, privacy page update.

**Out:** email verification, self-service reset, Google login, `AGRONOMIST` / `FIELD_WORKER` permissions, sharing a farm, admin screens, saving scan history. The web app does not save scans today, and no route creates the `model_inference` row a scan needs, so scan history is its own project.

**This has failed if:** the public demo starts asking for a login, demo parcels are shown as a user's own, or one user's parcels stay on screen after another signs in.

## 5. How it behaves

| Session state | Map and water pages | Header |
|---|---|---|
| `loading` | Loading state; no sample flash | Space reserved |
| `anonymous` | Sample data, changes stay in the browser | "Sign in" |
| `authenticated` | Real API only. Failures show an error, never sample data. | Name menu: Account, Sign out |
| `expired` (a 401 while working) | Current page and unsaved drawing stay; banner "Your session ended. Sign in again." | "Sign in" |
| `unavailable` (API unreachable at start) | Sample data, plus a notice that accounts cannot be reached | "Sign in" |

- No page is locked. Diagnostics, progression, blog and information pages are the same for everyone.
- Setting a data mode to `sample` still forces sample data for everyone.
- If `VITE_API_BASE_URL` is an empty string, as on the hosted site now, all account UI is hidden. The frontend can merge before the API is online.
- After sign-in, the user returns to the page they came from. Only paths inside this site are accepted.
- Signed-out leaf diagnosis uses the ML service's built-in advice. Gemini advice needs an account, which also limits paid calls.
- A new account with no fields sees "Create your first field": draw the outline, name it, save, then draw parcels inside it. The outline stays visible.

## 6. Contract between frontend and backend

Auth bodies use camelCase. Errors are ProblemDetails with an extra `code`.

```ts
type SessionUser = { id: string; email: string; fullName: string; role: 'FARM_OWNER' | 'ADMIN' };
```

| Route (`/api/v1/auth/…`) | Body | Success | Errors |
|---|---|---|---|
| `GET session` | none | 200 `{ user: SessionUser \| null }` | none; signed out is a 200 |
| `POST register` | `{ email, password, fullName }` | 201 `{ user }` + cookie | 400 with `errors`; 409 `email_taken`; 429 |
| `POST login` | `{ email, password }` | 200 `{ user }` + cookie | 401 `invalid_credentials`; 429 |
| `POST logout` | none | 204, also when signed out | none |
| `POST change-password` | `{ currentPassword, newPassword }` | 204, this session stays signed in, others end | 400 `invalid_password`; 400 with `errors` |
| `POST delete-account` | `{ password }` | 204, cookie cleared | 400 `invalid_password`; 409 `active_irrigation` |

Other routes:

- 401 `not_signed_in`: no valid session.
- 403 `forbidden`: signed in, but not an admin. 403 `origin_not_allowed`: failed the check in §7.
- **404 for another person's field, parcel, event or scan.** A 403 would confirm that the ID exists.
- 409 `max_fields_reached` or `max_parcels_reached`.
- 429 `rate_limited`, with a `Retry-After` header and `retryAfterSeconds`.

Rules:

- Password: 10 to 128 characters, no other composition rules. Name: 1 to 120. Email: up to 255, trimmed, unique regardless of upper or lower case.
- Wrong email, wrong password, disabled account and locked account all give the same 401 text: "Email or password is incorrect, or sign-in is paused after too many tries."
- `role` sent to `register` is ignored. New accounts are always `FARM_OWNER`.
- `POST /fields` ignores `owner_id`. `POST /scans` ignores the uploader ID. Both use the session.

## 7. Security rules

- **Closed by default.** A fallback policy requires a signed-in user on every route. Public routes are marked one by one, so a forgotten new route is closed, not open.
- **Cookie:** `agritech_session`, HttpOnly, `SameSite=Lax`, Secure in production, no `Domain`, 14 days, renewed with use.
- **Cross-site requests:** for POST, PUT, PATCH and DELETE, an `Origin` header that is present must be in `Cors:AllowedOrigins`. This backs up SameSite, which does not separate subdomains.
- **CORS:** allowed origins come from configuration, with credentials enabled. Never a wildcard.
- **Lockout:** 5 wrong passwords pause that account for 5 minutes.
- **Rate limits:** register, login, change password and delete account together 10 per minute per IP; Gemini advice 10 per hour per user.
- **Limits per account:** 5 fields and 50 parcels. The soil simulator and daily weather job run for every parcel in the database.
- **Disabling a user:** by hand in SQL, setting `is_active = false` and a new `security_stamp`. Open sessions end within 5 minutes.
- Passwords and cookies are never logged.

### Who can call what

| Access | Routes |
|---|---|
| Public | `auth/session`, `auth/register`, `auth/login`, `auth/logout`; `GET phenology/crops`, `kc`, `curve`; `GET advisories/*` |
| Signed in | `POST irrigation/evaluate` (calculation only); `POST advisories/resolve`; `auth/change-password`; `auth/delete-account`; GeoJSON sample and test routes |
| Signed in, own data only | all `fields`, `parcels`, `scans`, `spatial/locate-coordinate`, `spatial/geojson/parcels`, and every route with a `parcelId` |
| Admin | `POST weather/ingest`; `DELETE advisories/*`; `force_refresh: true`; `mqtt/*`; `simulator/status`; `telemetry/ingestion/status` |

`WeatherForecastController` is template code and is deleted.

**Background workers** (weather, simulator, telemetry, valves) must keep seeing all parcels. For that reason ownership is checked at the API edge, not with a global database filter.

## 8. Who does what

| Person | Work |
|---|---|
| Backend teammate | Backend plan, then the hosting work in §9 |
| Frontend teammate | Frontend plan, Tasks 1 to 5: session, forms, map and water pages, field creation |
| Kerem | Release: frontend plan Tasks 6 and 7 (privacy text, turning it on). For the ML service, nothing for login. The website must not send the session cookie to the ML service. Its rate limit is a separate item in the launch brief. |
| Everyone | Agree on §6. Every pull request needs a teammate's review before it is merged into `main`. |

## 9. Before starting and before going online

**Before starting**

1. Done: the frontend refactor is merged into `main`. See `REFACTOR_AUDIT.md`.
2. The missing irrigation index gets its own migration.
3. The backend teammate agrees to §6. The frontend can start before that with fake API responses, but a change to §6 changes its work.

**Before turning it on at `sagrim.com`**

1. The backend, its database and the message broker are hosted, and the API answers at `api.sagrim.com`. Container files for all three, including a migration step, were already prepared on 2026-12-28. They are not in this repository; ask Kerem for the `postponed-api` folder. They still need permanent storage for the cookie keys, the new settings from the backend plan, and a public address.
2. The API reads the real visitor IP from the proxy. Otherwise all visitors share one rate limit.
3. Cookie signing keys are stored on a permanent volume. Otherwise each deploy signs everyone out.
4. Database and MQTT passwords are not the defaults, and PostgreSQL is not reachable from the internet.
5. The simulator clock issue (Phase 3 review §3.1) is fixed, or real accounts get wrong watering data.
6. The new privacy text goes live in the same release.
7. The team has chosen a private contact address for password help (§10).

**Release order:** backend, then a check on the real domain, then the frontend settings. To roll back, restore the current frontend settings; the site returns to demo mode.

Netlify preview links (`*.netlify.app`) are a different site, so sign-in will not work there. Test on localhost or the real domain. Locally, use `localhost` for both parts, not `127.0.0.1` for one of them.

## 10. Known limitation: forgotten passwords

**Version 1 has no "forgot password" email. A team member resets the password by hand.** Accepted on 2026-12-30.

How it works:

1. The person writes to the team's private contact address. The public GitHub issues page is not suitable, because their email address would be visible to everyone.
2. A team member with server access runs `dotnet AgriTech.Api.dll reset-password <email>`. It prints a temporary password once and ends that person's open sessions.
3. The team member sends the temporary password **only to the email address on the account**, never to another address, even if the request came from one. This is the only proof of who is asking.
4. The person signs in and changes it on the Account page.

Related limitation: email addresses are not verified, so someone can sign up with an address that is not theirs.

To remove both limits later, add an email provider and a verified domain. Identity already creates the reset and confirmation tokens.

## 11. Still open

- **Backend teammate:** do you agree with the contract in §6 and with owning the hosting work in §9?
- **Team:** which private contact address should the sign-in page show? Needed before release, not before starting.
