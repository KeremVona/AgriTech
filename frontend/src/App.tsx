import { lazy, Suspense } from 'react';
import { BrowserRouter, Routes, Route, Navigate } from 'react-router-dom';
import { LandingPage } from './pages/LandingPage';
import { NotFoundPage } from './pages/NotFoundPage';
import { PageLoader } from './components/ui/PageLoader';
import { ScrollToTop } from './components/ui/ScrollToTop';

const FieldMapPage = lazy(() => import('./pages/FieldMapPage').then((module) => ({ default: module.FieldMapPage })));
const DiseaseProgressionPage = lazy(() => import('./pages/DiseaseProgressionPage').then((module) => ({ default: module.DiseaseProgressionPage })));
const progressionRoute = <Suspense fallback={<PageLoader label="disease progression" />}><DiseaseProgressionPage /></Suspense>;

const LeafDiagnosticsPage = lazy(() => import('./pages/LeafDiagnosticsPage').then((module) => ({ default: module.LeafDiagnosticsPage })));
const diagnosticsRoute = <Suspense fallback={<PageLoader label="leaf diagnostics" />}><LeafDiagnosticsPage /></Suspense>;

const fieldMapRoute = <Suspense fallback={<PageLoader label="field map" />}><FieldMapPage /></Suspense>;

const ParcelIrrigationPage = lazy(() => import('./pages/ParcelIrrigationPage').then((module) => ({ default: module.ParcelIrrigationPage })));
const parcelIrrigationRoute = <Suspense fallback={<PageLoader label="water dashboard" />}><ParcelIrrigationPage /></Suspense>;

const BlogIndexPage = lazy(() => import('./pages/BlogIndexPage').then((module) => ({ default: module.BlogIndexPage })));
const BlogPostPage = lazy(() => import('./pages/BlogPostPage').then((module) => ({ default: module.BlogPostPage })));
const blogFallback = <PageLoader label="blog" />;

const AboutPage = lazy(() => import('./pages/AboutPage').then((module) => ({ default: module.AboutPage })));
const PrivacyPage = lazy(() => import('./pages/PrivacyPage').then((module) => ({ default: module.PrivacyPage })));
const TermsPage = lazy(() => import('./pages/TermsPage').then((module) => ({ default: module.TermsPage })));
const pageFallback = <PageLoader label="page" />;

function App() {
  return (
    <BrowserRouter>
      <ScrollToTop />
      <Routes>
        {/* Landing Page Route */}
        <Route path="/" element={<LandingPage />} />

        {/* Dedicated Disease Progression Studio (SPEC-UI-007) */}
        <Route path="/disease-progression" element={progressionRoute} />

        {/* Deprecated Experimental Sandbox Route: Redirect to Canonical Production Studio */}
        <Route path="/disease-progression-experimental" element={<Navigate to="/disease-progression" replace />} />

        {/* Dedicated AI Leaf Diagnostics Workbench Routes (SPEC-UI-006) */}
        <Route path="/diagnostics" element={diagnosticsRoute} />
        <Route path="/leaf-scanner" element={diagnosticsRoute} />

        <Route path="/map" element={fieldMapRoute} />
        <Route path="/fields/:fieldId/parcels" element={fieldMapRoute} />
        <Route path="/field-map" element={<Navigate to="/map" replace />} />

        {/* Parcel Water Dashboard (Phase 3: TODO-307 / 308 / 309) */}
        <Route path="/parcels/:parcelId/irrigation" element={parcelIrrigationRoute} />

        {/* Blog: one Markdown file per post in src/content/blog */}
        <Route path="/blog" element={<Suspense fallback={blogFallback}><BlogIndexPage /></Suspense>} />
        <Route path="/blog/:slug" element={<Suspense fallback={blogFallback}><BlogPostPage /></Suspense>} />

        {/* About, privacy and terms */}
        <Route path="/about" element={<Suspense fallback={pageFallback}><AboutPage /></Suspense>} />
        <Route path="/privacy" element={<Suspense fallback={pageFallback}><PrivacyPage /></Suspense>} />
        <Route path="/terms" element={<Suspense fallback={pageFallback}><TermsPage /></Suspense>} />

        {/* Unknown addresses get a real "not found" page */}
        <Route path="*" element={<NotFoundPage />} />
      </Routes>
    </BrowserRouter>
  );
}

export default App;
