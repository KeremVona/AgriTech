# Refactor Audit: frontend

Scope: `frontend/` only. `backend/` belongs to another team member and was only searched for references. `ml-service/` was not audited.
Branch: `refactor/frontend-debt`, from `main` at `d9b2f47`.

## Codebase map

- **Stack:** React 19, React Router 7, Vite 8, Tailwind 4, TypeScript 6, Leaflet + Geoman, Turf, Recharts, WebGL. Hosted on Netlify.
- **Entry points:** `index.html` → `src/main.tsx` → `src/App.tsx`. Every page except the landing page is `React.lazy`.
- **Layers:** `pages/` → `components/`, `hooks/` → `services/` → `utils/`, `models/` → `types/`. `utils/` and `models/` are pure, so Node can test them without a browser.
- **Dynamic loading:** `React.lazy` routes, a lazy chart, a lazy map drawing manager, and blog posts found with `import.meta.glob`.
- **Tests:** plain Node scripts in `scripts/`. Most import `src/**/*.ts` directly. **Four read source files as text** (`test_production_assembly`, `test_landing_content`, `test_progression_links`, `verify_assets`), so a symbol can be in use without any import.
- **No component tests exist.** Page behaviour was therefore checked with a scripted headless Chrome run.

## Baseline (before any change)

| Check | Command | Result |
| :--- | :--- | :--- |
| Tests | `npm test` | exit 0 (29 script runs) |
| Lint | `npm run lint` | exit 0 |
| Types + build | `npm run build` | exit 0 |

Static tools (run from outside the project, nothing installed in it): knip for unused code, madge for circular imports, jscpd for copies. Every "unused" result was re-checked by hand with a search over `src`, `scripts`, configs and docs, because knip did not notice use from the tests.

---

## Final state

| Check | Command | Result |
| :--- | :--- | :--- |
| Tests | `npm test` | exit 0 |
| Lint | `npm run lint` | exit 0 |
| Types + build | `npm run build` | exit 0 |
| Circular imports | madge | 0 (was 5) |
| Behaviour | scripted Chrome, new build against original | same in all 5 flows: map writes (API mode), map drawing on two routes, studio, map outlines |

10 items done, 3 deferred, 0 reverted, 3 existing bugs logged at the end of this file.

---

## Findings

### DEBT-01: Request, timeout and cancel code is copied four times in the parcel service
- **Status:** `[x] Done`
- **Location:** `frontend/src/services/farmMapService.ts`: `loadParcelMapData`, `saveParcel`, `updateParcelMetadata`, `deleteParcelBoundary`
- **Impact:** High
- **Risk:** Low
- **Evidence:** Each function repeats the same ~45 lines: `AbortController`, `cancelled` promise, 5,000 ms timer, network error wrapping, the 404/5xx rule, `Promise.race`, and `finally` cleanup. Only the URL, the method, two message texts and the response reader differ. A fix to timeout or cancel handling must be made four times.
- **Proposed Refactor:** One private function `requestParcels` in the same file that takes those differences. Exported functions keep their signatures, messages and error types.
- **Verification Plan:** `test:map` (covers success, 404, 5xx, 4xx, network failure, timeout, cancel, sample mode), lint, types, build, browser create/edit/delete.
- **Files changed:** `frontend/src/services/farmMapService.ts` (390 → 303 lines).
- **Verified:** old and new versions compared in 2,520 cases (operation × data mode × 20 server outcomes × cancel timing): same requests, results, error classes, messages and listener cleanup. All 29 test scripts, oxlint, `tsc -b` and `vite build` pass.

### DEBT-02: Crop and soil lookup is copied five times with `as any`
- **Status:** `[x] Done`
- **Location:** `findCrop(...)` / `findSoil(...)` calls in `utils/parcelMetadataPolicy.ts` (`validateParcelForm`, `buildParcelCreatePayload`), `utils/parcelDrawerState.ts` (`getInitialDrawerFormData`, `buildDrawerSubmitData`), `services/farmMapService.ts` (`buildOptimisticFeature`)
- **Impact:** High
- **Risk:** Low
- **Evidence:** The same five-field list, in the same order, appears five times for crops and five times for soils. The order decides which value wins, so one edited copy would make the form and the saved request disagree. 16 `as any` casts exist only for this.
- **Proposed Refactor:** `findCropIn(record)` and `findSoilIn(record)` next to `findCrop` / `findSoil`, holding the field order once.
- **Verification Plan:** `test_parcel_metadata`, `test_parcel_drawer`, `test_farm_map_crud`, types, lint, build.
- **Files changed:** `frontend/src/utils/parcelMetadataPolicy.ts`, `frontend/src/utils/parcelDrawerState.ts`, `frontend/src/services/farmMapService.ts`. 10 copies → 2 helpers, 16 `as any` removed.
- **Verified:** old and new form, payload and drawer functions compared on 168,076 inputs (every mix of 7 values in the 5 crop fields and the 5 soil fields), plus the 2,520 service cases: identical. All 29 test scripts, oxlint, `tsc -b` and `vite build` pass.

### DEBT-03: The "where do writes go" rule is copied three times
- **Status:** `[x] Done`
- **Location:** `frontend/src/pages/FieldMapPage.tsx`: `deleteParcel`, `persistShape`, `handleDrawerSave`
- **Impact:** High
- **Risk:** Low
- **Evidence:** Three identical blocks build `effectiveConfig` (with a hard-coded fallback URL) and `writeMode`. This rule decides whether a user's change reaches the server or stays local.
- **Proposed Refactor:** Compute `apiBaseUrl` and `writeMode` once in the component.
- **Verification Plan:** types, lint, build, browser create/edit/delete/reshape in API and sample modes.
- **Files changed:** `frontend/src/pages/FieldMapPage.tsx`. 3 copies → 1.
- **Verified:** scripted Chrome run compared with the original build: create, edit, drag and delete send the same requests with the same bodies and show the same notices, with a working and a failing server, and in sample mode. All 29 test scripts, oxlint, `tsc -b` and `vite build` pass.

### DEBT-04: Types files import the helpers that import them (5 circular imports)
- **Status:** `[x] Done`
- **Location:** `frontend/src/types/farmMapDrawing.ts:27-40`, `frontend/src/types/parcelMetadata.ts:65-88`
- **Impact:** Medium
- **Risk:** Low
- **Evidence:** madge reports 5 cycles, for example `types/parcelMetadata.ts` ↔ `utils/parcelStyling.ts`. They come from re-exports at the end of both files. Nobody uses those re-exports: all 17 importers in `src` take types only, and no script imports either file.
- **Proposed Refactor:** Delete the re-export blocks.
- **Verification Plan:** repo search, types, `test:map`, build, madge shows 0 cycles.
- **Files changed:** `frontend/src/types/farmMapDrawing.ts`, `frontend/src/types/parcelMetadata.ts`.
- **Verified:** madge: 5 circular imports → 0. All 29 test scripts, oxlint, `tsc -b` and `vite build` pass.

### DEBT-05: Unused files
- **Status:** `[x] Done`
- **Location:** `src/App.css`, `src/components/Irrigation/index.ts`, `src/components/DiseaseProgressionViewer/DiagnosticOverlayCard.tsx`, `src/components/DiseaseProgressionViewer/ProgressionSlider.tsx`
- **Impact:** Medium
- **Risk:** Low
- **Evidence:** `App.css` holds one comment and is not imported. The Irrigation index has no importer. The two components (291 lines) appear only in the viewer's `index.ts`, which no app code imports. No test or doc names them.
- **Proposed Refactor:** Delete the four files and the four matching lines in the viewer's `index.ts`.
- **Verification Plan:** repo search, `test:assembly`, types, build.
- **Files changed:** deleted `src/App.css`, `src/components/Irrigation/index.ts`, `DiagnosticOverlayCard.tsx`, `ProgressionSlider.tsx`; 4 lines removed from `DiseaseProgressionViewer/index.ts`.
- **Verified:** search over all tracked files finds no use outside the deleted files and the viewer index (two mentions of the Irrigation index remain in a historical plan document). All 29 test scripts, oxlint, `tsc -b` and `vite build` pass.

### DEBT-06: Parcel ID matching is written out six times
- **Status:** `[x] Done`
- **Location:** `pages/FieldMapPage.tsx` (`drawerMetrics`, `handlePolygonDelete`, `handleDrawerSave`), `utils/farmMapPage.ts` (`removeDrawnParcel`, `updateParcelInCollection`)
- **Impact:** Medium
- **Risk:** Low
- **Evidence:** Five copies of "turn `feature.id` and `properties.id` into text and compare with the target", plus a set-based variant in the `collection` memo. The rule exists because IDs can be text or numbers and sit in two places.
- **Proposed Refactor:** One `matchesParcelId(feature, id)` in `utils/farmMapPage.ts` for the five equal copies. The set-based variant and `applyGeometryOverrides` ask a different question and stay.
- **Verification Plan:** `test_farm_map_page`, `test_farm_map_crud` (both ID locations and numeric IDs), types, build, browser run.
- **Files changed:** `frontend/src/utils/farmMapPage.ts`, `frontend/src/pages/FieldMapPage.tsx`. 5 copies → `matchesParcelId`.
- **Verified:** old and new compared on 1,188 id combinations (text, number, missing, empty, both locations): identical. Scripted Chrome create/edit/drag/delete run is identical to the original build. All 29 test scripts, oxlint, `tsc -b` and `vite build` pass.

### DEBT-07: Production studio code is named "Experimental", with a second set of names and types
- **Status:** `[x] Done`
- **Location:** `services/progressionService.ts`, `hooks/useProgressionData.ts`, `types/progression.ts`
- **Impact:** Medium
- **Risk:** Medium
- **Evidence:** Five things have two exported names each, for example `getExperimentalCropProgression` and `getCropProgression`. The file itself calls the second set "canonical production aliases". `ExperimentalCropProgressionData` and `ExperimentalProgressionManifest` are field-for-field copies of `CropProgressionData` and `ProgressionManifest`.
- **Proposed Refactor:** Keep the production names and the types in `types/progression.ts`; delete the "Experimental" names. One test imports an old name and gets the new one. The `/progression-experimental/` asset folder, the old redirect route and the manifest `version` text are visible outside the code and stay.
- **Verification Plan:** repo search, `test:crops`, `test:assembly`, types, build, browser studio run.
- **Files changed:** `frontend/src/services/progressionService.ts`, `frontend/src/hooks/useProgressionData.ts`, `frontend/scripts/test_8crops_expansion.js` (names only, same assertions).
- **Verified:** manifest, crop lookup and stage lookup compared with the original (1,768 slider positions): identical. Scripted Chrome run over 8 crops × 3 view modes: same page text and same canvas pixels. All 29 test scripts, oxlint, `tsc -b` and `vite build` pass.

### DEBT-08: Styling code contains a workaround that only serves the test
- **Status:** `[x] Done`
- **Location:** `frontend/src/utils/parcelStyling.ts`: `resolveParcelFeatureStyle`; `frontend/scripts/test_parcel_styling.js:110,112,123`
- **Impact:** Medium
- **Risk:** Low
- **Evidence:** The function sets `stroke: true, fill: true`, then replaces both with hidden getters that return colours "so consumers asserting style.stroke/style.fill receive the resolved strings". The only such consumers are three test lines. Leaflet copies options with `for…in`, which skips hidden properties, so it never sees them. `color` and `fillColor` already hold the same values.
- **Proposed Refactor:** Remove both properties and the getters. The three test lines check `color` / `fillColor`, with the same expected values.
- **Verification Plan:** compare the visible properties before and after for all palettes, `test_parcel_styling`, types, build, browser check of the drawn outline attributes.
- **Files changed:** `frontend/src/utils/parcelStyling.ts`, `frontend/scripts/test_parcel_styling.js` (3 duplicate assertions removed; the lines next to them already check `color` / `fillColor`).
- **Verified:** old and new compared on 126 styles, read the way Leaflet reads them: identical. Scripted Chrome run: outline attributes and computed colours are identical for plain, selected and deselected parcels. All 29 test scripts, oxlint, `tsc -b` and `vite build` pass.

### DEBT-09: The frontend README describes features and details that do not exist
- **Status:** `[x] Done`
- **Location:** `frontend/README.md`
- **Impact:** Medium
- **Risk:** Low
- **Evidence:** It lists a Three.js 3D plant explorer and a regional risk map; neither exists in `src` or `package.json`. It says soils are Clay / Loam / Sandy Loam / Silt Loam (code: Sand / Sandy Loam / Silt / Clay), crop cards show emoji and family badges (they show a colour dot and a name), labels look like `🍅 Tomato • North Field (1.45 ha)` (code: `North Field · Tomato`), the selected class is `farm-map-parcel-selected` (code: `ag-parcel-polygon-selected`), delete is "instant" (it asks first), and Geoman is in the page chunk (it is separate).
- **Proposed Refactor:** Correct those statements only. No rewrite.
- **Verification Plan:** check each new statement against the code.
- **Files changed:** `frontend/README.md` (10 places).
- **Verified:** each new statement checked against the code; the backend irrigation paths were matched to the controller routes (response shapes were not compared). "3D explorer" and "risk engine" are now marked as planned, as in the project design documents. All 29 test scripts, oxlint, `tsc -b` and `vite build` pass.

### DEBT-10: Small leftovers: duplicate view-mode types and a misplaced comment
- **Status:** `[x] Done`
- **Location:** `DiseaseProgressionViewer.tsx:39-40`, `DiseaseProgressionViewer/types.ts:11`, `utils/timelapseRecorder.ts:131`
- **Impact:** Low
- **Risk:** Low
- **Evidence:** `TrajectoryViewMode` is declared twice; `FoliarViewMode` is a copy of `ProgressionViewMode`; `ComparisonMode` is never used. The comment "Wrap recording execution in Promise" sits above unrelated code.
- **Proposed Refactor:** Use the types from `types.ts`, delete the copies, the unused type and the comment.
- **Verification Plan:** repo search, types, `test:canvas`, `test:assembly`, build.
- **Files changed:** `DiseaseProgressionViewer.tsx`, `DiseaseProgressionViewer/types.ts`, `utils/timelapseRecorder.ts`.
- **Verified:** search finds no use of the removed names. Types and one comment only; scripted Chrome studio run is identical to the original build. All 29 test scripts, oxlint, `tsc -b` and `vite build` pass.

### DEBT-11: `FieldMapPage` does too many jobs
- **Status:** `[ ] Deferred (Needs Approval)`
- **Location:** `frontend/src/pages/FieldMapPage.tsx`: `FieldMapView`
- **Impact:** High
- **Risk:** High
- **Evidence:** One component holds 11 state values, local edits on top of server data, all server writes, drawer data and the full page layout (about 580 lines). State values depend on each other: `pendingParcel`, `drawnParcels`, `selectedParcel` and `drawerMode` must change together.
- **Proposed Refactor:** Move the edit state and the writes into a `useParcelEditing` hook, leaving layout in the page.
- **Why deferred:** it rewrites a core module that has no component tests. Add tests for create, edit, reshape, delete and failed save first.

### DEBT-12: `ProgressionCanvasViewport` and the viewer `index.ts` are unused but a test requires them
- **Status:** `[ ] Deferred (Needs Approval)`
- **Location:** `DiseaseProgressionViewer/ProgressionCanvasViewport.tsx` (294 lines), `DiseaseProgressionViewer/index.ts`, `scripts/test_production_assembly.js:52-76`
- **Impact:** Medium
- **Risk:** High
- **Evidence:** No app code uses either file; the page renders `DiseaseProgressionViewer.tsx`, which has its own canvas code. But the test demands 16 names in `index.ts`, and the design spec names the component.
- **Proposed Refactor:** Delete both files and test 2 of the assembly script.
- **Why deferred:** it means removing a written project requirement, not only dead code.

### DEBT-13: One parcel form type carries two or three names for each value
- **Status:** `[ ] Deferred (Needs Approval)`
- **Location:** `types/parcelMetadata.ts` (`ParcelFormData`), `utils/parcelDrawerState.ts`, `utils/parcelMetadataPolicy.ts`, `services/farmMapService.ts`
- **Impact:** Medium
- **Risk:** High
- **Evidence:** A crop name may arrive as `cropName`, `crop` or `crop_name`; the same holds for soil, date and field. This is the root cause of DEBT-02 and most remaining `any`.
- **Proposed Refactor:** Convert server data to one shape where it enters the app, then drop the extra names.
- **Why deferred:** it changes what these functions accept, and the tests fix today's behaviour for every name.

## Looked at and left alone

- **Request code in `irrigationService.ts`** resembles DEBT-01, but after that fix only two copies remain, with different error classes and rules. Two is not enough to share.
- **Base URL check** (`utils/farmMapPage.ts`, `utils/irrigationConfig.ts`), **Replay button** (two landing demos), **pending-parcel discard** and **drawn-shape update** (`FieldMapPage`), **texture cleanup** (`ProgressionShaderRenderer`): two copies each.
- **`treatmentBranchingModel.ts` and `progressionService.ts`** are long because they hold data tables.
- **Exports used only in their own file** (about 30): harmless; removing `export` would be churn.
- **TODO comments** in `content/about.ts` and `content/legal.ts` are the owner's notes about missing content.

---

## Discovered Bugs

All three existed before this work and were confirmed on the original build. **Not fixed**, because this task must not change behaviour.

### BUG-01: Dragging a parcel sends the same save request twice
- **Location:** `frontend/src/components/FarmMap/FarmMapContainer.tsx`, `onEachFeature`: the `pm:edit` and `pm:dragend` handlers
- **Evidence:** One drag in a scripted Chrome run (API mode) sent two identical `PUT /api/v1/parcels/p66` requests. Geoman fires both events for a drag, and both handlers save.
- **Effect:** Twice the server writes. If the server fails, the undo also runs twice.
- **Likely fix:** Save on one of the two events for a drag. Check that vertex edits still save.

### BUG-02: Wrong area for parcels with several parts or with holes
- **Location:** `frontend/src/pages/FieldMapPage.tsx`, `drawerMetrics`; `frontend/src/utils/farmMapPage.ts`, `geometryAreaHa`
- **Evidence:** The edit drawer measures only the first part: a two-part parcel of 4.87 ha shows 0.97 ha. `geometryAreaHa` ignores holes: a parcel of 7.80 ha counts as 8.77 ha after a reshape. The map label code (`resolveAreaHa` in `ParcelCentroidLabelsLayer.tsx`) handles both cases.
- **Effect:** The page shows a wrong area. The area is not sent to the server.
- **Likely fix:** Use the label's area rule in all three places.

### BUG-03: A parcel can look selected when it is not
- **Location:** `frontend/src/components/FarmMap/FarmMapContainer.tsx`, `ParcelLayer`
- **Evidence:** Steps: open a parcel, delete it while the server fails, press Cancel, then drag another parcel. The first parcel gets the thick "selected" outline again although nothing is selected. The map layer keeps the style function it was created with and uses it on the next refill.
- **Effect:** Visual only.
- **Likely fix:** Apply the current style again after each refill.
