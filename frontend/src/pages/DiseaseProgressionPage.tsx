import { useCallback, useRef, useState } from 'react';
import { Link, useSearchParams } from 'react-router-dom';
import type { SupportedCropId } from '../models/agronomicTimelineModel.ts';
import { DiseaseProgressionViewer } from '../components/DiseaseProgressionViewer/DiseaseProgressionViewer.tsx';
import { CompactCropSelectorRail } from '../components/DiseaseProgressionViewer/CompactCropSelectorRail.tsx';
import { DEFAULT_CROP_SPECIMENS } from '../components/DiseaseProgressionViewer/types.ts';
import { AppHeader } from '../components/ui/AppHeader.tsx';
import { usePageTitle } from '../hooks/usePageTitle.ts';
import { isScanDetectable, readProgressionCrop } from '../utils/progressionLinks.ts';

const HOW_IT_WORKS = [
  { title: 'Illustrated stages', body: 'Each stage is a generated picture of the same leaf, from healthy to severe.' },
  { title: 'Weather sets the pace', body: 'Near the disease’s favourite temperature and humidity it moves faster; outside them it slows or stops.' },
  { title: 'Treat and compare', body: 'Pick a moment to spray and compare it with no treatment. Numbers are rough estimates.' },
] as const;

export function DiseaseProgressionPage() {
  usePageTitle('Disease progression');
  const [searchParams, setSearchParams] = useSearchParams();
  const [selectedCrop, setSelectedCrop] = useState<SupportedCropId>(() => readProgressionCrop(`?${searchParams.toString()}`) ?? 'tomato');
  // The viewer owns the timeline position; the page only hands it to the next crop, so dragging must not re-render the page.
  const progressRef = useRef(0);
  const [startProgress, setStartProgress] = useState(0);
  const trackProgress = useCallback((percentage: number) => {
    progressRef.current = percentage;
  }, []);
  const selectCrop = (cropId: SupportedCropId) => {
    if (cropId !== selectedCrop) setStartProgress(progressRef.current);
    setSelectedCrop(cropId);
    setSearchParams({ crop: cropId }, { replace: true });
  };
  const scanDetectable = isScanDetectable(selectedCrop);

  return (
    <div className="ui-page min-h-screen antialiased">
      <a
        href="#main"
        className="sr-only focus:not-sr-only focus:fixed focus:left-4 focus:top-4 focus:z-50 focus:rounded-md focus:bg-ui-ink focus:px-3 focus:py-2 focus:text-white"
      >
        Skip to content
      </a>
      <AppHeader />

      <main id="main" className="mx-auto max-w-6xl px-4 pb-20 pt-10 sm:px-6 sm:pt-14">
        <div className="text-center">
          <h1 className="text-[36px] font-medium leading-[1.08] tracking-[-0.025em] text-ui-ink sm:text-5xl">Watch a disease grow</h1>
          <p className="mx-auto mt-3 max-w-lg text-balance text-[17px] leading-relaxed text-ui-ink-2">
            Pick a crop and drag the timeline to see how the leaf changes, day by day.
          </p>
          <p className="mx-auto mt-4 inline-flex max-w-lg items-center gap-2 rounded-full bg-ui-warm px-3 py-1 text-[13px] text-ui-ink-2">
            <span aria-hidden="true" className="h-1.5 w-1.5 shrink-0 rounded-full bg-amber-500" />
            Illustrative simulation — not a forecast for your field
          </p>
        </div>

        <section aria-label="Choose a crop" className="mt-10">
          <CompactCropSelectorRail crops={DEFAULT_CROP_SPECIMENS} selectedCrop={selectedCrop} onSelectCrop={selectCrop} />
          <p className="mt-3 flex flex-wrap items-center gap-x-2 gap-y-1 text-[13px] text-ui-ink-3">
            <span className="inline-flex items-center gap-1.5">
              <span aria-hidden="true" className="h-2 w-2 rounded-full bg-ui-accent" />
              Also detected by{' '}
              <Link to="/diagnostics" className="text-ui-accent-hover underline underline-offset-2 hover:text-ui-ink">
                leaf diagnostics
              </Link>
            </span>
            {!scanDetectable && <span>· This disease is simulation only — the leaf scan can’t detect it.</span>}
          </p>
        </section>

        <section aria-label="Disease progression" className="mt-6">
          <DiseaseProgressionViewer
            key={selectedCrop}
            cropId={selectedCrop}
            initialPercentage={startProgress}
            onPercentageChange={trackProgress}
          />
        </section>

        <section aria-labelledby="how-title" className="mt-20">
          <h2 id="how-title" className="text-center text-2xl font-medium tracking-[-0.01em] text-ui-ink sm:text-[28px]">
            How it works
          </h2>
          <ul role="list" className="mt-8 grid gap-8 sm:grid-cols-3">
            {HOW_IT_WORKS.map((point, index) => (
              <li key={point.title} className="border-t border-ui-line pt-5">
                <span className="text-sm tabular-nums text-ui-ink-3">0{index + 1}</span>
                <h3 className="mt-1 text-base font-medium text-ui-ink">{point.title}</h3>
                <p className="mt-1 text-sm leading-relaxed text-ui-ink-2">{point.body}</p>
              </li>
            ))}
          </ul>
        </section>
      </main>
    </div>
  );
}
