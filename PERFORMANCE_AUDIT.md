# Frontend performance audit

Date: 2026-12-30 · Branch: `perf/frontend-audit` · Scope: `frontend/` only (the backend and `ml-service/` are not touched).

## The app in short

- **Stack:** React 19, React Router 7, Vite 8 (Rolldown), Tailwind 4, TypeScript 6, Leaflet + Geoman, Recharts, WebGL. Hosted on Netlify.
- **Entry:** `index.html` → `src/main.tsx` → `src/App.tsx`. The landing page is in the entry bundle; every other page is a lazy chunk.
- **Hot paths:** landing page load, `/map` load and panning, water dashboard load and polling, progression slider.
- **Commands:** `npm test` (29 Node script runs), `npm run lint` (oxlint), `npm run build` (`tsc -b && vite build`). There was no benchmark.

## Baseline (before any change)

`npm test`, `npm run lint` and `npm run build` all passed.

Measured with headless Chrome against a production build served locally with gzip. "Slow 4G" means 1.6 Mbps and 150 ms latency. Map tiles and Google Fonts are stubbed, so they are not in these numbers. JS sizes are gzip.

| What | Baseline |
|---|---|
| Hero video file | 5,978,534 bytes |
| First video frame, slow 4G | 2,897 ms |
| Leaf images, landing page scrolled to the end | 617 KB (11 images) |
| Leaf images, `/diagnostics` | 191 KB (4 images) |
| Leaf images, `/disease-progression` | 604 KB |
| Water dashboard usable / chart visible, slow 4G | 1,877 / 2,038 ms |
| Water dashboard script time, 25 s idle with 5 s polling | 141 ms |
| `/map` visible, slow 4G | 2,108 ms, after 236 KB of JS |
| SVG paths created to show 100 parcels | 200 |
| Label nodes rebuilt over 4 map pans, 100 parcels | 200 |
| Script time for 200 progression slider inputs | 160 ms |

## Result

PERF-01 to PERF-09 are done, one commit each. PERF-10 was rejected and PERF-11 is postponed by the owner.

| What | Before | After |
|---|---|---|
| Hero video file | 5.98 MB | 2.29 MB |
| Leaf images: landing / diagnostics / progression | 617 / 191 / 604 KB | 174 / 35 / 279 KB |
| Water dashboard usable, slow 4G | 1,877 ms | 1,319 ms |
| Water dashboard script time, 25 s idle | 141–246 ms | 13–15 ms |
| Repeat visit to `/diagnostics`, slow 4G | 959 ms, 10 requests | 609 ms, 1 request |
| `/map` visible, slow 4G | 2,018 ms | 1,628 ms |
| SVG paths created for 100 parcels | 200 | 100 |
| Label nodes rebuilt over 4 pans | 200 | 0 |
| Script time for 200 slider inputs | 189 ms | 106 ms |

---

## Findings

### PERF-01: Shrink the hero video
- **Status:** `[x] Done`
- **Location:** `frontend/public/media/landing-hero.mp4`, played by `HeroVideo` in `frontend/src/components/Landing/LandingHero.tsx:9`
- **Impact:** High. It autoplays on every landing visit and weighs more than everything else on the page together.
- **Risk:** Low
- **Root Cause:** 9 s of 1080p H.264 at 5.1 Mbps, shown at most 1,024 CSS px wide. It carries a 192 kbps audio track although the player is always `muted`. The `moov` index is at the end of the file, so the browser must fetch the tail before it can show a frame.
- **Proposed Fix:** Re-encode at the same size and frame rate (H.264 CRF 29), drop the audio, move the index to the front. Same file name.
- **Verification Plan:** File size, SSIM against the original, side-by-side frame, time to first frame on slow 4G, video still plays.
- **Files changed:** `frontend/public/media/landing-hero.mp4`
- **Result:** 5,978,534 → 2,287,363 bytes (−62%), SSIM 0.976, no visible difference in a side-by-side frame. The whole 9 s clip needs about 11 s on slow 4G instead of 30 s, so it stalls far less. The first frame is only slightly earlier (2,897 → 2,823 ms) because the page's JS comes first. Tests, lint and type check pass.
- **Command:** `ffmpeg -i landing-hero.mp4 -an -c:v libx264 -preset slow -crf 29 -pix_fmt yuv420p -movflags +faststart out.mp4`

### PERF-02: Load the water chart library after the water page
- **Status:** `[x] Done`
- **Location:** `frontend/src/pages/ParcelIrrigationPage.tsx:8` (static import), `frontend/src/components/Irrigation/ParcelTelemetryChart.tsx:2`
- **Impact:** High. The page chunk is 436 KB (126 KB gzip), nearly all Recharts and its dependencies. The water budget and the valve controls cannot appear until it is downloaded and run.
- **Risk:** Low
- **Root Cause:** The chart is statically imported by the page, so the parts that need no chart wait for it.
- **Proposed Fix:** `React.lazy` for `ParcelTelemetryChart`, with a placeholder of the same height.
- **Verification Plan:** Page chunk size; time until the page and the chart are visible on slow 4G.
- **Files changed:** `frontend/src/pages/ParcelIrrigationPage.tsx`
- **Result (slow 4G, median of 3):** page usable 1,877 → 1,319 ms (−30%). The page chunk went from 436 KB to 41 KB; Recharts is its own 395 KB chunk. The chart itself appears about 80 ms later (2,038 → 2,116 ms) because it now needs its own request. Tests, lint and type check pass.

### PERF-03: Let browsers cache the built files
- **Status:** `[x] Done`
- **Location:** `frontend/public/` (no `_headers` file)
- **Impact:** High for returning visitors and every full page load. `curl -I https://sagrim.com/assets/index-*.js` returns `Cache-Control: public,max-age=0,must-revalidate`, so each JS, CSS, image and video file costs a round trip even when unchanged.
- **Risk:** Low
- **Root Cause:** Netlify's default. Files in `/assets/` have a content hash in the name and never change.
- **Proposed Fix:** A `_headers` file: one week for `/assets/*`, one day for the unhashed images and video. Not one year: `_redirects` answers a missing chunk with `index.html` and status 200, and a browser would keep that wrong answer for as long as we allow.
- **Verification Plan:** File is in `dist/`, Netlify's own parser accepts it, repeat-visit time with these headers applied.
- **Files changed:** `frontend/public/_headers` (new)
- **Result (slow 4G, median of 3, `/diagnostics`):** second visit 959 → 609 ms, requests to the server 10 → 1. Netlify's own `@netlify/headers-parser` reads the three rules without errors and the file is in `dist/`. This was tested with a local server that sends the same headers; check once on the live site after the deploy with `curl -I https://sagrim.com/assets/<file>.js`.
- **Trade-off:** a replaced image or video under the same name can take up to a day to reach returning visitors. Rename the file to show it at once. PERF-01 itself is not affected (browsers have no long-lived copy yet).

### PERF-04: Use small leaf thumbnails where leaves are shown small
- **Status:** `[x] Done`
- **Location:** `frontend/src/components/Landing/landingContent.ts:126`, `frontend/src/components/Landing/FeaturePreviews.tsx:92`, `frontend/src/components/Diagnostics/SamplePicker.tsx:31`, `frontend/src/components/DiseaseProgressionViewer/CompactCropSelectorRail.tsx:101`
- **Impact:** Medium. 800×800 images (18–89 KB each) are shown at 48–128 px. That is most of the image weight on three pages.
- **Risk:** Low
- **Root Cause:** The studio's full-size textures are reused as thumbnails.
- **Proposed Fix:** 256×256 WebP copies in `public/progression-experimental/thumbs/`, used only at these four places. Large views keep the originals.
- **Verification Plan:** Image KB per page, no broken images, a chosen sample still opens the full-size photo, asset test covers the new files.
- **Files changed:** 24 new files in `frontend/public/progression-experimental/thumbs/`, `landingContent.ts`, `FeaturePreviews.tsx`, `SamplePicker.tsx`, `CompactCropSelectorRail.tsx`, and the tests `scripts/verify_assets.js` (every stage picture must have a thumbnail) and `scripts/test_landing_content.js`
- **Result:** leaf images on the landing page 617 → 174 KB, `/diagnostics` 191 → 35 KB, `/disease-progression` 604 → 279 KB. No broken images; choosing a sample still opens the full-size photo. Tests, lint and type check pass.
- **New crops:** resize each `*_stage*` picture to 256×256 WebP (quality 82) into `thumbs/`. The asset test fails if one is missing.

### PERF-05: Build each parcel once when the map opens
- **Status:** `[x] Done`
- **Location:** `ParcelLayer` in `frontend/src/components/FarmMap/FarmMapContainer.tsx:84`
- **Impact:** Medium. 100 parcels create 200 SVG paths, with styles and event handlers, on load and whenever the parcel count changes.
- **Risk:** Low
- **Root Cause:** `<GeoJSON data={collection}>` already builds the layers. The effect on `[collection]` then clears them and adds them again.
- **Proposed Fix:** Skip the refill when the layer was just created from the same collection.
- **Verification Plan:** Count created paths (200 → 100); selecting, editing and deleting still work.
- **Files changed:** `frontend/src/components/FarmMap/FarmMapContainer.tsx`
- **Result:** 200 → 100 SVG paths created to show 100 parcels. In headless Chrome, corner editing, moving, drawing, discarding and deleting give the same results as before the change. Tests, lint and type check pass.

### PERF-06: Stop rebuilding every parcel label when the map pans
- **Status:** `[x] Done`
- **Location:** `ParcelCentroidLabelsLayer` in `frontend/src/components/FarmMap/ParcelCentroidLabelsLayer.tsx:89`
- **Impact:** Medium. Grows with the number of parcels, during panning.
- **Risk:** Low
- **Root Cause:** Tile loading changes `tileStatus` in `FarmMapContainer`, which re-renders the labels. Each render makes a new `L.divIcon` per parcel, and react-leaflet replaces the marker's DOM when the icon object changes.
- **Proposed Fix:** `React.memo` on the component. Its props are stable while only container state changes.
- **Verification Plan:** Label nodes rebuilt over 4 pans; labels still change with zoom and selection.
- **Files changed:** `frontend/src/components/FarmMap/ParcelCentroidLabelsLayer.tsx`
- **Result (100 parcels):** label nodes rebuilt over 4 pans 200 → 0, created while the map opens 400 → 200. Labels still switch to dots when zoomed out and still show the selection. The map edit test gives the same results. Tests, lint and type check pass.

### PERF-07: Render the progression page once per slider step
- **Status:** `[x] Done`
- **Location:** `frontend/src/pages/DiseaseProgressionPage.tsx:29,81`, `frontend/src/components/DiseaseProgressionViewer/DiseaseProgressionViewer.tsx:116`
- **Impact:** Medium. Slider dragging is this page's main interaction.
- **Risk:** Low
- **Root Cause:** Every step sets state in the viewer and in the page. The page re-renders (crop rail included) and passes the value back as `initialPercentage`; the viewer sees a changed prop and renders a second time. The page only needs the value when the crop changes.
- **Proposed Fix:** Keep the live value in a ref; copy it to state when another crop is chosen.
- **Verification Plan:** Script time for 200 inputs; the position is still kept after switching crop.
- **Files changed:** `frontend/src/pages/DiseaseProgressionPage.tsx`
- **Result:** script time for 200 slider inputs 189 → 106 ms (−44%; three alternating runs each, 187/190/190 against 98/106/108). The timeline position is still kept after switching crop (42 stays 42). Tests, lint and type check pass.

### PERF-08: Do not redraw the chart when other water data refreshes
- **Status:** `[x] Done`
- **Location:** `ParcelTelemetryChart` in `frontend/src/components/Irrigation/ParcelTelemetryChart.tsx:93`
- **Impact:** Low to medium. Constant background work while the page is open, which matters on phones.
- **Risk:** Low
- **Root Cause:** The budget and 24 h polls each update the page twice (loading, then data). Each update re-renders the Recharts tree although the chart's props did not change; it has its own 60 s poll.
- **Proposed Fix:** `React.memo` on the chart.
- **Verification Plan:** Script time over 25 s of polling.
- **Files changed:** `frontend/src/components/Irrigation/ParcelTelemetryChart.tsx`
- **Result:** script time over 25 s of 5 s polling 206 / 246 → 15 / 13 ms (two runs each, before and after side by side). The first baseline run gave 141 ms. The chart keeps its own 60 s refresh and still follows the page's Refresh button through `refreshToken`. Tests, lint and type check pass.

### PERF-09: Show the map before the drawing library loads
- **Status:** `[x] Done`
- **Location:** `frontend/src/components/FarmMap/FarmMapContainer.tsx:15`, `frontend/src/components/FarmMap/FarmMapDrawingManager.tsx:4`
- **Impact:** High. Geoman is about half of the map page's JS and `/map` cannot draw anything without it, although drawing is only possible inside a field.
- **Risk:** Medium. Geoman attaches itself when a map is created, so a late load must attach it to the existing map.
- **Root Cause:** Static import of the drawing manager.
- **Proposed Fix:** `React.lazy` for the drawing manager, fetched right after the map mounts. If the map has no Geoman yet, attach it with Geoman's own `L.PM.reInitLayer`. Its stylesheet stays where it is, so the CSS order does not change.
- **Verification Plan:** Time until the map is visible; draw, edit, move and delete work both on a direct field link and after going from `/map` to a field.
- **Files changed:** `frontend/src/components/FarmMap/FarmMapContainer.tsx`, `frontend/src/components/FarmMap/FarmMapDrawingManager.tsx`
- **Result (slow 4G):** map visible about 2,018 → 1,628 ms (−19%; six alternating runs of 3 loads each, no overlap between before and after). JS needed before the map appears 235 → 162 KB; the total is unchanged because the drawing tools follow right after. Corner editing, moving, drawing, discarding and deleting work on a direct field link and after going from `/map` to a field. Pressing Draw before the tools have arrived also works: drawing starts as soon as they do. The page stylesheet is byte-for-byte the same. Tests, lint and type check pass.
- **Note:** some earlier timing runs stalled. The cause was the test setup (faked map tiles in headless Chrome), not the app: the stall also happened before this change, and 36 loads without faked tiles had none.

### PERF-10: Shrink photos in the browser before upload
- **Status:** `[ ] Rejected` (owner decision, 2026-12-30: photos are uploaded as they are)
- **Location:** `classifyLeafImage` in `frontend/src/services/diagnosticsService.ts`
- **Impact:** High on a phone connection: photos up to 10 MB are sent as they are. At 750 kbps upload, a 4 MB photo takes about 45 s.
- **Risk:** High. It changes what the model sees and could change diagnoses.
- **Root Cause:** The original `File` is put in the form data.
- **Proposed Fix:** Re-encode to about 1,600 px on the long side, JPEG quality 0.9.
- **Verification Plan:** Run the external test set with and without the resize and compare accuracy before switching it on.

### PERF-11: Host the fonts with the site
- **Status:** `[ ] Deferred` (owner decision, 2026-12-30: not yet)
- **Location:** `frontend/index.html:15-17`, `frontend/src/content/legal.ts:110`
- **Impact:** Medium. The stylesheet from `fonts.googleapis.com` blocks the first paint and needs a connection to another host.
- **Risk:** High by the rules of this task: a new dependency (or font files in the repository) and a change to the privacy text.
- **Root Cause:** Render-blocking third-party stylesheet.
- **Proposed Fix:** Self-host Inter and JetBrains Mono, remove the Google Fonts entry from the privacy page.
- **Verification Plan:** First paint on slow 4G with real fonts, same look.

## Checked and left alone

- **Treatment and progression models:** 1–2 µs per call; not a bottleneck.
- **Splitting the landing page out of the entry bundle:** react-dom is most of that bundle. The rest is small, and landing visitors would pay an extra round trip.
- **Dragging a parcel corner:** 0 label rebuilds in 40 moves.
- **Listeners, timers, recordings, object URLs:** all cleaned up.
- **WebGL renderer:** already draws once per animation frame, caches uniform locations and frees its textures.
