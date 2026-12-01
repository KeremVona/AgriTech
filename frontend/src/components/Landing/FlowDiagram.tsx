import type { ReactNode } from 'react';
import type { FlowSection, FlowStep } from './landingContent.ts';
import { PointColumns, Reveal, SectionHeading } from './primitives.tsx';

function Chip({ step, hub = false }: { step: FlowStep; hub?: boolean }) {
  return (
    <li
      title={step.detail}
      className={`rounded-full border px-3 py-1 text-[13px] ${hub ? 'border-ui-accent-line bg-ui-accent-soft font-medium text-ui-accent-hover' : 'border-ui-line bg-ui-bg text-ui-ink-2'}`}
    >
      {step.title}
    </li>
  );
}

function Arrow() {
  return (
    <li aria-hidden="true" className="text-ui-ink-3">
      →
    </li>
  );
}

/**
 * A landing section that shows the feature working: an animated demo, then the pipeline behind it as one
 * compact "under the hood" row, then three short points.
 */
export function FlowDiagram({ flow, demo }: { flow: FlowSection; demo: ReactNode }) {
  const titleId = `${flow.id}-title`;
  return (
    <section id={flow.id} aria-labelledby={titleId} className="scroll-mt-20 px-4 py-20 sm:px-6 sm:py-24">
      <div className="mx-auto max-w-6xl">
        <Reveal>
          <SectionHeading id={titleId}>{flow.title}</SectionHeading>
          {flow.subtitle && <p className="mx-auto mt-4 max-w-xl text-center text-[17px] leading-relaxed text-ui-ink-2">{flow.subtitle}</p>}
        </Reveal>
        <Reveal className="mt-12">{demo}</Reveal>
        <Reveal>
          <div className="mt-6 flex flex-col items-center gap-2 sm:flex-row sm:justify-center">
            <span className="text-xs font-medium text-ui-ink-3">Under the hood</span>
            <ol role="list" aria-label="How it works, step by step" className="flex flex-wrap items-center justify-center gap-2">
              {flow.inputs.map((step, index) => (
                <FragmentChip key={step.title} step={step} first={index === 0} />
              ))}
              <Arrow />
              <Chip step={flow.hub} hub />
              {flow.outputs.map((step) => (
                <FragmentChip key={step.title} step={step} />
              ))}
            </ol>
          </div>
          <PointColumns points={flow.points} />
        </Reveal>
      </div>
    </section>
  );
}

function FragmentChip({ step, first = false }: { step: FlowStep; first?: boolean }) {
  return (
    <>
      {!first && <Arrow />}
      <Chip step={step} />
    </>
  );
}
