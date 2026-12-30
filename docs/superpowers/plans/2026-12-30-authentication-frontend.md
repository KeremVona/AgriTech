# Authentication Frontend Implementation Plan

> **For agentic workers:** REQUIRED SUB-SKILL: Use superpowers:subagent-driven-development (recommended) or superpowers:executing-plans to implement this plan task-by-task. Steps use checkbox (`- [ ]`) syntax for tracking.

**Goal:** Let people sign up and work on their own farm, while the demo stays open to everyone.

**Architecture:** One session store decides whether each page uses sample data or the API. API services share one fetch function that sends the cookie and reports an ended session. Rules live in pure modules tested by Node scripts; React components only show them.

**Tech Stack:** React 19, TypeScript 6, React Router 7, Tailwind 4, Leaflet, Node test scripts.

**Spec:** `docs/superpowers/specs/2026-12-30-authentication-design.md`. Sections (§) below refer to it.

## Global Constraints

- Start from the newest `origin/main`. It contains the frontend refactor; `REFACTOR_AUDIT.md` explains what moved.
- `REFACTOR_AUDIT.md` also lists three known map bugs. Do not fix them in this branch. BUG-01 means one drag sends two saves; that is not caused by this work.
- Tasks 1 to 5 are one pull request, reviewed by a teammate before merging. Tasks 6 and 7 are done by Kerem at release.
- `VITE_GIS_API_BASE_URL` and `VITE_API_BASE_URL` must name the same address, because the cookie belongs to one host.
- Work in `frontend/` only, except Task 7. Branch: `feat/web-auth`.
- No new dependencies.
- Imports use `.ts` / `.tsx` endings. Pure modules do not read `import.meta.env`. No enums and no constructor parameter properties.
- The session is never written to `localStorage` or `sessionStorage`.
- Requests to the ML service never include credentials.
- With `VITE_API_BASE_URL=''`, the site looks and behaves as it does now.
- After every task: `npm test`, `npm run lint` and `npm run build` pass.

## Review Focus

1. **User A signs out and B signs in on the same tab** → A's parcels, drawings and open drawer are gone at once. Task 4.
2. **The session ends while a drawn parcel is unsaved** → the drawing stays, and can be saved after signing in again. Task 4.
3. **A sign-in link with `?returnTo=//evil.example`** → the user lands on `/map`. Task 3.
4. **The API is down when a signed-in user opens the map** → an error or a clear notice, never demo parcels presented as theirs. Tasks 1 and 4.
5. **Double-click or slow network on Sign up** → one request, and the button shows progress. Task 3.

## Files

| File | Job |
|---|---|
| `src/types/auth.ts` | Session and user types |
| `src/utils/authPolicy.ts` | Pure rules: data mode, return path, form checks |
| `src/services/authService.ts` | The auth calls |
| `src/services/apiFetch.ts` | Fetch with the cookie, and the 401 signal |
| `src/auth/SessionProvider.tsx`, `src/auth/useSession.ts` | Session state for React |
| `src/pages/SignInPage.tsx`, `RegisterPage.tsx`, `AccountPage.tsx` | Screens |
| `src/components/ui/AccountMenu.tsx`, `SessionBanner.tsx` | Header entry and notices |
| `src/services/fieldService.ts`, `src/components/FarmMap/FieldForm.tsx` | Field creation |

---

### Task 1: Session rules

**Files:** Create `src/types/auth.ts`, `src/utils/authPolicy.ts`, `scripts/test_auth_policy.js`; modify `package.json`

**Interfaces:**
- Produces:

```ts
type SessionUser = { id: string; email: string; fullName: string; role: 'FARM_OWNER' | 'ADMIN' };
type SessionStatus = 'loading' | 'anonymous' | 'authenticated' | 'expired' | 'unavailable';
type Session = { status: SessionStatus; user: SessionUser | null };
type ConfiguredMode = 'auto' | 'api' | 'sample';

isAuthEnabled(apiBaseUrl: string | undefined): boolean
resolveDataMode(configured: ConfiguredMode, session: Session, authEnabled: boolean): ConfiguredMode | 'wait'
safeReturnPath(raw: string | null): string
validateRegistration(input: { email: string; password: string; fullName: string }): Partial<Record<'email' | 'password' | 'fullName', string>>
```

- [ ] **Step 1:** Write the failing tests:

```js
assert.equal(isAuthEnabled(''), false);
assert.equal(isAuthEnabled(undefined), true); // local default API address

// resolveDataMode(configured, session, enabled)
// 'sample' + any session            -> 'sample'
// 'auto'   + loading                -> 'wait'
// 'auto' or 'api' + anonymous       -> 'sample'
// 'auto' or 'api' + unavailable     -> 'sample'
// 'auto' or 'api' + authenticated   -> 'api'
// 'auto' or 'api' + expired         -> 'api'
// any mode, auth disabled           -> the configured mode, unchanged

assert.equal(safeReturnPath('/fields/1/parcels?x=1'), '/fields/1/parcels?x=1');
for (const bad of [null, '', 'map', '//evil.example', '/\\evil.example', 'https://evil.example', 'javascript:alert(1)', '/sign-in', '/register'])
  assert.equal(safeReturnPath(bad), '/map');

// validateRegistration: 9-character password -> password error; 10 -> none;
// 129 -> error; blank name -> error; 121-character name -> error; 'a@b' -> none; 'ab' -> email error
```

- [ ] **Step 2:** Add `"test:auth": "node --experimental-strip-types scripts/test_auth_policy.js"` and append it to `test`. Run it. Expected: FAIL, module not found.
- [ ] **Step 3:** Implement both files. The email check only looks for text on both sides of one `@`; the server decides the rest.
- [ ] **Step 4:** Run `npm run test:auth`. Expected: PASS.
- [ ] **Step 5:** Commit: `feat(auth): add session rules`

### Task 2: API calls with the session cookie

**Files:** Create `src/services/apiFetch.ts`, `src/services/authService.ts`, `scripts/test_auth_service.js`; modify `src/services/farmMapService.ts`, `src/services/irrigationService.ts`, `src/services/diagnosticsService.ts`, `package.json`

**Interfaces:**
- Produces: `apiFetch: typeof fetch`; `onSessionEnded(listener: () => void): () => void`.
- Produces: `fetchSession`, `register`, `signIn`, `signOut`, `changePassword`, `deleteAccount`. Each takes `{ apiBaseUrl, signal?, fetchImpl? }` plus its body. Failures throw `AuthError` with `status`, `code: string | null`, `message`, `fieldErrors` and `retryAfterSeconds: number | null`.

- [ ] **Step 1:** Write the failing tests with a fake `fetchImpl`:
  - `apiFetch` sends `credentials: 'include'` and keeps the caller's headers and signal.
  - A 401 calls the listener once and still returns the response. A 403 does not.
  - `signIn` with 401 throws `invalid_credentials` and does **not** call the listener.
  - `fetchSession` rejects a malformed user, and gives up after 5,000 ms.
  - A 429 fills `retryAfterSeconds` from the body, or else from the header.
  - The existing map, irrigation and advice services use `apiFetch` when no `fetchImpl` is given.
  - `classifyLeafImage` still calls plain `fetch` with no `credentials`.
- [ ] **Step 2:** Add the script to `test:auth`. Run it. Expected: FAIL.
- [ ] **Step 3:** Implement. Change only the default `fetchImpl` in the three services: four functions in `farmMapService.ts`, `requestJson` in `irrigationService.ts`, and `resolveBackendAdvisory` in `diagnosticsService.ts`. `authService` sends credentials itself and does not use `apiFetch`.
- [ ] **Step 4:** Run `npm test`. Expected: PASS.
- [ ] **Step 5:** Commit: `feat(auth): send the session cookie with API calls`

Needs the backend's new CORS settings to work locally. Until then, use `sample` mode.

### Task 3: Session provider, screens and header

**Files:** Create `src/auth/SessionProvider.tsx`, `src/auth/useSession.ts`, the three pages, `src/components/ui/AccountMenu.tsx`, `src/components/ui/SessionBanner.tsx`; modify `src/main.tsx`, `src/App.tsx`, `src/components/ui/AppHeader.tsx`, `src/pages/FieldMapPage.tsx` (navigation only)

**Interfaces:**
- Consumes: Tasks 1 and 2.
- Produces: `useSession(): { session: Session; authEnabled: boolean; signIn; register; signOut; changePassword; deleteAccount; retry }`.
- Routes: `/sign-in`, `/register`, `/account`, loaded lazily.

- [ ] **Step 1:** Implement the provider. Load the session once at start. `onSessionEnded` changes `authenticated` to `expired` and keeps `user`. A network error, timeout or 5xx gives `unavailable`. With auth disabled, make no request and stay `anonymous`.
- [ ] **Step 2:** Build the pages with the existing `ui-*` tokens and `BUTTON` styles. Requirements:
  - Real `<form>` elements with visible labels. `autocomplete` values: `email`, `name`, `current-password`, `new-password`.
  - A show/hide password button. Pasting is allowed.
  - Errors sit beside their field, are linked with `aria-describedby`, and focus moves to the first one.
  - The submit button is disabled during the request and says "Signing in…" or "Creating account…".
  - Form values stay after an error. A 429 says how many seconds to wait.
  - The sign-in page says: "Forgot your password? Email the project team." It links to `ACCOUNT_HELP_EMAIL`, a new constant in `src/content/legal.ts`. While that is empty, show the text without a link. Do not use the GitHub issues link, because it is public (spec §10).
  - The register page links to Privacy.
  - The account page has a change password form: current password and new password. It confirms success in place.
  - Visiting `/sign-in` or `/register` while signed in goes to `safeReturnPath(returnTo)`. `/account` while signed out goes to sign-in.
  - Delete account asks for the password and states what will be removed. For `active_irrigation`, say: "Stop the running irrigation first."
- [ ] **Step 3:** Add `AccountMenu` to `AppHeader` and to both field map menus. Reserve its width while loading so the header does not move. Add `SessionBanner` for `expired` and `unavailable`, using the §5 text. The "Sign in" link carries the current path and query as `returnTo`.
- [ ] **Step 4:** Check by hand at 375 px and 1280 px, with keyboard only: register, wrong password, change password, sign out, double-click submit, and `?returnTo=//evil.example`. Set `VITE_API_BASE_URL=''` and confirm that no account UI appears.
- [ ] **Step 5:** Run `npm test`, `npm run lint`, `npm run build`. Expected: PASS.
- [ ] **Step 6:** Commit: `feat(auth): add sign in, sign up and account pages`

### Task 4: Demo when signed out, own data when signed in

**Files:** Modify `src/pages/FieldMapPage.tsx`, `src/pages/ParcelIrrigationPage.tsx`, `src/pages/LeafDiagnosticsPage.tsx`, `src/services/diagnosticsService.ts`, `scripts/test_diagnostics_validation.js`

**Interfaces:** Consumes `useSession`, `resolveDataMode`.

- [ ] **Step 1:** Write the failing test: when diagnosis runs with `useBackendAdvice: false`, no call is made to `/advisories/resolve` and the ML advice is returned.
- [ ] **Step 2:** Add that option to the existing diagnosis function, default `true`. The page passes `true` only for `authenticated`.
- [ ] **Step 3:** In the map and water pages, replace the configured mode with `resolveDataMode(...)`. For `wait`, show the existing loading state. Pass the resolved config to every child; `IrrigationControlCard` and `ParcelTelemetryChart` fall back to a default config if none is given.
- [ ] **Step 4:** Set `key={session.user?.id ?? 'demo'}` on `LoadedFieldMap`, and include the same value in the `WaterDashboard` key. This is required: `useFarmMapData` keeps the previous parcels while loading and after errors. `expired` keeps `user`, so the key does not change and unsaved drawings survive.
- [ ] **Step 5:** Signing in again from an expired session must not lose the drawing. On the map and water pages, make the banner's sign-in link open in a new tab, and refresh the session when the window gets focus while `expired`. If the refresh still finds no user, stay `expired`. If a different user signed in, the key changes and the page resets.
- [ ] **Step 6:** Check by hand with two accounts:
  - A signs out, B signs in: no parcel of A appears at any moment.
  - Draw a parcel, delete the cookie, save: the banner appears and the drawing stays. Sign in in the new tab, return, save: it works.
  - Stop the API and press the map's own refresh button while signed in: an error appears and no sample data is added.
  - With the API still stopped, reload the browser page: the state is `unavailable`, so the demo appears together with the notice that accounts cannot be reached.
- [ ] **Step 7:** Run all checks. Commit: `feat(auth): use the demo only when signed out`

### Task 5: Create a field

**Files:** Create `src/services/fieldService.ts`, `src/components/FarmMap/FieldForm.tsx`, `scripts/test_field_service.js`; modify `src/pages/FieldMapPage.tsx`, `src/components/FarmMap/FarmMapContainer.tsx`, `src/utils/farmMapPage.ts`, `package.json`

**Interfaces:**
- Produces:

```ts
type FarmField = { id: string; name: string; boundary: GeoJSON.Polygon | null }; // null in lists
listFields(options: { apiBaseUrl: string; signal?: AbortSignal; fetchImpl?: typeof fetch }): Promise<FarmField[]>
getField(options: { apiBaseUrl: string; fieldId: string; signal?: AbortSignal; fetchImpl?: typeof fetch }): Promise<FarmField>
createField(options: { apiBaseUrl: string; name: string; locationName: string | null; boundary: GeoJSON.Polygon; signal?: AbortSignal; fetchImpl?: typeof fetch }): Promise<FarmField>
mergeFieldOptions(fields: FarmField[], loaded: { id: string; name: string }[]): { id: string; name: string }[]
```

- [ ] **Step 1:** Note the backend shape: `GET /fields` leaves out `boundary_geom` to stay small, and only `GET /fields/{id}` returns it. Property names are snake_case (`FieldDtos.cs`).
- [ ] **Step 2:** Write the failing tests:
  - `createField` sends `name`, `location_name` and `boundary_geom`, and no `owner_id`.
  - `listFields` accepts items without `boundary_geom`; `getField` returns the polygon.
  - A 409 `max_fields_reached` shows the server's text.
  - A field with no parcels appears in `mergeFieldOptions`, and an ID in both lists appears once.
- [ ] **Step 3:** Implement the service. Add the script to `test:map`.
- [ ] **Step 4:** On the map, in `api` mode only:
  - Load fields next to parcels. Use them for the field selector and the `unknownField` check.
  - With no fields, replace the "No parcels returned by the live API" notice with "Create your first field" and a button.
  - The button turns on polygon drawing. A finished shape opens `FieldForm` (name required, location optional), not the parcel drawer. Cancel removes the shape.
  - After saving, go to `/fields/{id}/parcels`.
  - "New field" is also available when fields exist.
- [ ] **Step 5:** Load the selected field with `getField` and draw its outline as a non-clickable dashed line under the parcels, and fit the map to it when it has no parcels.
- [ ] **Step 6:** When a parcel save fails with 400, 409 or 422, show the server's `detail` or `message` instead of "HTTP 422". `requestParcels` in `farmMapService.ts` is the one place to change. Otherwise a user who draws outside the field cannot tell what went wrong.
- [ ] **Step 7:** Check by hand with a new account: create a field, add a parcel, refresh, open its water page. Then draw a parcel outside the field and read the message.
- [ ] **Step 8:** Run all checks. Commit: `feat(map): create a field from the map`

### Task 6: Privacy, terms and README

**Files:** Modify `src/content/legal.ts`, `frontend/README.md`, `frontend/.env.example`, root `README.md`

- [ ] **Step 1:** Rewrite these privacy sections to match §5 to §7, and update `LEGAL_UPDATED`: intro, `no-accounts`, `what-we-handle`, `ai-advice`, `map-and-parcels`, `browser-storage`, `retention`, `kvkk`. They must state:
  - An account is optional. It stores name, email, a password hash and the farm data you create.
  - One required cookie keeps you signed in for up to 14 days. There is no tracking.
  - Field shapes can show where your land is. Only your account can open them in the app; the project team can access the database.
  - Account data is kept until you delete the account, and how to do that.
  - Demo changes stay in the browser.
- [ ] **Step 2:** Read the terms page and fix any line that says there are no accounts.
- [ ] **Step 3:** Document the new meaning of `auto` and `api`: signed out always means sample data.
- [ ] **Step 4:** Have both teammates read the legal text. Commit: `docs: describe accounts and the session cookie`

### Task 7: Turn it on

**Files:** Modify `.github/workflows/deploy-frontend.yaml`

**Do not start until every item in §9 "Before turning it on" is done.** Tasks 1 to 5 can merge earlier because account UI is hidden. **Task 6 must not reach `main` before this task**, or the live privacy page will describe accounts that do not exist.

- [ ] **Step 1:** Confirm `ACCOUNT_HELP_EMAIL` is set. On the real API, check: `GET https://api.sagrim.com/api/v1/auth/session` returns `{"user":null}`; the login cookie is Secure and HttpOnly; `GET /api/v1/fields` without a cookie is 401.
- [ ] **Step 2:** Set `VITE_API_BASE_URL: https://api.sagrim.com`, `VITE_GIS_DATA_MODE: auto`, `VITE_IRRIGATION_DATA_MODE: auto`. Replace the outdated comment.
- [ ] **Step 3:** After deploying, check on `sagrim.com`: the demo works signed out; two test accounts cannot open each other's parcel links; sign-in works in Safari and on a phone. Then delete the test accounts.
- [ ] **Step 4:** To roll back, revert this one commit and redeploy.
