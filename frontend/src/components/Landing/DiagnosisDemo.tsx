import { useEffect, useState } from 'react';
import { CLINICAL_SAMPLE_PRESETS } from '../../services/diagnosticsService.ts';
import { usePlayOnView } from '../../hooks/usePlayOnView.ts';

/** The tomato sample from the diagnostics page, so the demo shows the real model output for that leaf. */
const SAMPLE = CLINICAL_SAMPLE_PRESETS[0];
const FIRST_SENTENCE = SAMPLE.agronomicAdvisory.immediateAction.split('. ')[0].replace(/\.?$/, '.');
/** Lesions on the sample leaf, in % of the photo, lit up while it is scanned. */
const SPOTS = [
  { x: 38, y: 34, delay: 450 },
  { x: 62, y: 48, delay: 750 },
  { x: 44, y: 63, delay: 1050 },
] as const;

type Phase = 'idle' | 'scan' | 'result';
const STEPS = ['Photo', 'Model', 'Advice'] as const;

function useCountUp(target: number, active: boolean, durationMs = 900): number {
  const [value, setValue] = useState(0);
  useEffect(() => {
    if (!active) return;
    let frame = 0;
    const start = performance.now();
    const tick = (now: number) => {
      const t = Math.min(1, (now - start) / durationMs);
      setValue(target * (1 - (1 - t) ** 3));
      if (t < 1) frame = requestAnimationFrame(tick);
    };
    frame = requestAnimationFrame(tick);
    return () => cancelAnimationFrame(frame);
  }, [target, active, durationMs]);
  return active ? value : 0;
}

/**
 * Landing demo for "From one photo to a treatment plan": a sample leaf is scanned, then the real result card fills in.
 * Plays once when scrolled into view; "Replay" runs it again. Reduced motion shows the finished card.
 */
export function DiagnosisDemo() {
  const { ref, run, reduced, replay } = usePlayOnView<HTMLDivElement>();
  const [phase, setPhase] = useState<Phase>(reduced ? 'result' : 'idle');

  useEffect(() => {
    if (reduced || run === 0) return;
    const start = window.setTimeout(() => setPhase('scan'), 0);
    const done = window.setTimeout(() => setPhase('result'), 1900);
    return () => {
      window.clearTimeout(start);
      window.clearTimeout(done);
    };
  }, [run, reduced]);

  const showResult = phase === 'result';
  const confidence = useCountUp(SAMPLE.confidenceScore * 100, showResult && !reduced);
  const shownConfidence = reduced ? SAMPLE.confidenceScore * 100 : confidence;
  const activeStep = phase === 'idle' ? -1 : phase === 'scan' ? 1 : 2;
  const radius = 26;
  const circumference = 2 * Math.PI * radius;

  return (
    <div ref={ref}>
      <p className="sr-only">
        Example: a photo of a tomato leaf is diagnosed as {SAMPLE.condition} with {Math.round(SAMPLE.confidenceScore * 100)}% confidence,
        marked urgent, with the advice: {FIRST_SENTENCE}
      </p>

      <div aria-hidden="true" className="rounded-3xl bg-ui-warm p-4 sm:p-8">
        {/* Step strip */}
        <ol className="mb-6 flex items-center justify-center gap-2 text-[13px] sm:gap-3">
          {STEPS.map((step, index) => (
            <li key={step} className="flex items-center gap-2 sm:gap-3">
              {index > 0 && (
                <span className="relative h-px w-8 overflow-hidden bg-ui-line-strong sm:w-14">
                  <span
                    className="absolute inset-y-0 left-0 bg-ui-accent transition-[width] duration-700 ease-out"
                    style={{ width: activeStep >= index ? '100%' : '0%' }}
                  />
                </span>
              )}
              <span
                className={`rounded-full px-3 py-1 font-medium transition-colors duration-300 ${
                  activeStep >= index || (index === 0 && phase !== 'idle') ? 'bg-ui-ink text-white' : 'bg-ui-bg text-ui-ink-3'
                }`}
              >
                {step}
              </span>
            </li>
          ))}
        </ol>

        <div className="grid items-center gap-5 md:grid-cols-[minmax(0,0.85fr)_minmax(0,1.15fr)] md:gap-8">
          {/* Photo being scanned */}
          <div className="relative mx-auto aspect-[4/5] w-full max-w-[300px] overflow-hidden rounded-2xl border border-ui-line bg-ui-bg">
            <img src={SAMPLE.sampleImageUrl} alt="" loading="lazy" className="h-full w-full object-contain p-5" />
            {/* Viewfinder corners */}
            {['left-3 top-3 border-l-2 border-t-2', 'right-3 top-3 border-r-2 border-t-2', 'bottom-3 left-3 border-b-2 border-l-2', 'bottom-3 right-3 border-b-2 border-r-2'].map(
              (corner) => (
                <span key={corner} className={`absolute h-5 w-5 rounded-[3px] border-ui-ink/70 ${corner}`} />
              ),
            )}
            {phase === 'scan' && <span key={run} className="ui-scan-beam" />}
            {SPOTS.map((spot) => (
              <span
                key={`${spot.x}-${run}`}
                className={`absolute h-7 w-7 -translate-x-1/2 -translate-y-1/2 rounded-full border-2 border-amber-400 transition-[opacity,transform] duration-500 ${
                  phase === 'idle' ? 'scale-50 opacity-0' : 'scale-100 opacity-100'
                }`}
                style={{ left: `${spot.x}%`, top: `${spot.y}%`, transitionDelay: phase === 'scan' ? `${spot.delay}ms` : '0ms' }}
              />
            ))}
            <span
              className={`absolute bottom-3 left-1/2 -translate-x-1/2 whitespace-nowrap rounded-full bg-ui-ink px-3 py-1 text-xs font-medium text-white transition-opacity duration-300 ${
                phase === 'scan' ? 'opacity-100' : 'opacity-0'
              }`}
            >
              Checking 33 conditions…
            </span>
          </div>

          {/* Result card, same look as the real verdict card */}
          <div
            className={`rounded-2xl border border-ui-line bg-ui-bg p-5 shadow-[0_1px_2px_rgba(0,0,0,0.04),0_12px_32px_rgba(0,0,0,0.06)] transition-[opacity,transform] duration-700 ease-out sm:p-6 ${
              showResult ? 'translate-y-0 opacity-100' : 'translate-y-4 opacity-40'
            }`}
          >
            <div className="flex items-start justify-between gap-4">
              <div className="min-w-0">
                <p className="text-[13px] font-medium text-ui-ink-3">{SAMPLE.crop}</p>
                <p className="mt-0.5 text-2xl font-medium leading-tight tracking-[-0.01em] text-ui-ink">
                  {showResult ? SAMPLE.condition : 'Analysing…'}
                </p>
                <p className="mt-1 text-sm italic text-ui-ink-3">{showResult ? SAMPLE.scientificName : ' '}</p>
                <span
                  className={`mt-3 inline-flex items-center gap-1.5 rounded-full border border-ag-risk-critical-border bg-ag-risk-critical-bg px-2.5 py-0.5 text-xs font-medium text-red-700 transition-opacity duration-500 ${
                    showResult ? 'opacity-100' : 'opacity-0'
                  }`}
                >
                  <span className="h-1.5 w-1.5 rounded-full bg-red-600" />
                  Urgent
                </span>
              </div>
              <div className="flex flex-col items-center gap-1">
                <div className="relative h-[68px] w-[68px]">
                  <svg viewBox="0 0 64 64" className="h-full w-full -rotate-90">
                    <circle cx="32" cy="32" r={radius} fill="none" stroke="var(--color-ui-warm-strong)" strokeWidth="6" />
                    <circle
                      cx="32"
                      cy="32"
                      r={radius}
                      fill="none"
                      stroke="var(--color-ui-accent)"
                      strokeWidth="6"
                      strokeLinecap="round"
                      strokeDasharray={circumference}
                      strokeDashoffset={circumference * (1 - shownConfidence / 100)}
                    />
                  </svg>
                  <span className="absolute inset-0 flex items-center justify-center text-sm font-semibold tabular-nums text-ui-ink">
                    {Math.round(shownConfidence)}%
                  </span>
                </div>
                <span className="text-xs text-ui-ink-3">confidence</span>
              </div>
            </div>

            <div
              className={`mt-4 rounded-xl border border-ui-accent-line bg-ui-accent-soft p-3.5 transition-[opacity,transform] duration-500 ${
                showResult ? 'translate-y-0 opacity-100 delay-300' : 'translate-y-2 opacity-0'
              }`}
            >
              <p className="text-[13px] font-medium text-ui-accent-hover">Do today</p>
              <p className="mt-1 text-sm leading-relaxed text-ui-ink">{FIRST_SENTENCE}</p>
            </div>

            <div className="mt-4 space-y-2">
              {SAMPLE.topProbabilities.map((match, index) => (
                <div key={match.label}>
                  <div className="flex justify-between gap-3 text-[13px]">
                    <span className={index === 0 ? 'font-medium text-ui-ink' : 'text-ui-ink-2'}>{match.displayName}</span>
                    <span className="tabular-nums text-ui-ink-3">{showResult ? `${(match.probability * 100).toFixed(1)}%` : '—'}</span>
                  </div>
                  <div className="mt-1 h-1.5 overflow-hidden rounded-full bg-ui-warm-strong">
                    <div
                      className={`h-full rounded-full transition-[width] duration-1000 ease-out ${index === 0 ? 'bg-ui-accent' : 'bg-ui-ink-3/50'}`}
                      style={{ width: showResult ? `${Math.max(2, match.probability * 100)}%` : '0%', transitionDelay: `${400 + index * 120}ms` }}
                    />
                  </div>
                </div>
              ))}
            </div>
          </div>
        </div>
      </div>

      {!reduced && (
        <div className="mt-3 flex justify-end">
          <button
            type="button"
            onClick={replay}
            disabled={phase === 'scan'}
            className="inline-flex min-h-10 items-center gap-1.5 rounded-full px-3 text-sm text-ui-ink-2 transition-colors hover:bg-ui-warm hover:text-ui-ink disabled:opacity-40 focus-visible:outline-2 focus-visible:outline-ui-accent"
          >
            <svg viewBox="0 0 24 24" className="h-4 w-4" aria-hidden="true">
              <path d="M4 12a8 8 0 1 0 2.3-5.7M4 4v4h4" fill="none" stroke="currentColor" strokeWidth="1.8" strokeLinecap="round" strokeLinejoin="round" />
            </svg>
            Replay
          </button>
        </div>
      )}
    </div>
  );
}
