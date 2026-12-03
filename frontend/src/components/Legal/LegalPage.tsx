import { AppHeader } from '../ui/AppHeader.tsx';
import { LandingFooter } from '../Landing/LandingFooter.tsx';
import { LEGAL_UPDATED } from '../../content/legal.ts';
import type { LegalDocument } from '../../content/legal.ts';

const LINK =
  'rounded-sm text-ui-accent-hover underline underline-offset-[3px] hover:text-ui-ink focus-visible:outline-2 focus-visible:outline-ui-accent';

/** Calm long-form layout shared by the Privacy and Terms pages. */
export function LegalPage({ doc }: { doc: LegalDocument }) {
  return (
    <div className="ui-page min-h-screen antialiased">
      <a
        href="#main"
        className="sr-only focus:not-sr-only focus:fixed focus:left-4 focus:top-4 focus:z-50 focus:rounded-md focus:bg-ui-ink focus:px-3 focus:py-2 focus:text-white"
      >
        Skip to content
      </a>
      <AppHeader />

      <main id="main" className="px-4 pb-24 pt-10 sm:px-6 sm:pt-14">
        <article className="mx-auto max-w-[680px] text-[17px] leading-[1.7] text-ui-ink">
          <header className="border-b border-ui-line pb-8">
            <p className="text-sm text-ui-ink-3">
              Last updated <time dateTime={LEGAL_UPDATED}>{LEGAL_UPDATED}</time>
            </p>
            <h1 className="mt-3 text-balance text-[34px] font-semibold leading-[1.12] tracking-[-0.025em] text-ui-ink sm:text-[44px]">
              {doc.title}
            </h1>
            <p className="mt-4 text-[19px] leading-relaxed text-ui-ink-2">{doc.intro}</p>
          </header>

          <nav aria-label="On this page" className="mt-8 rounded-xl bg-ui-warm px-5 py-4">
            <p className="text-sm font-medium text-ui-ink">On this page</p>
            <ol role="list" className="mt-2 columns-1 gap-8 text-[15px] leading-snug sm:columns-2">
              {doc.sections.map((section) => (
                <li key={section.id} className="break-inside-avoid py-1">
                  <a href={`#${section.id}`} className="text-ui-ink-2 hover:text-ui-accent-hover hover:underline">
                    {section.heading}
                  </a>
                </li>
              ))}
            </ol>
          </nav>

          {doc.sections.map((section) => (
            <section key={section.id} aria-labelledby={section.id} className="mt-12">
              <h2
                id={section.id}
                className="scroll-mt-20 text-balance text-[26px] font-semibold leading-tight tracking-[-0.015em] text-ui-ink"
              >
                {section.heading}
              </h2>
              <div className="mt-3 space-y-4 break-words">
                {section.paragraphs?.map((text) => <p key={text}>{text}</p>)}
                {section.bullets && (
                  <ul role="list" className="list-disc space-y-2 pl-6 marker:text-ui-ink-3">
                    {section.bullets.map((text) => (
                      <li key={text}>{text}</li>
                    ))}
                  </ul>
                )}
                {section.after?.map((text) => <p key={text}>{text}</p>)}
                {section.link && (
                  <p>
                    <a href={section.link.href} target="_blank" rel="noopener noreferrer" className={LINK}>
                      {section.link.label}
                    </a>
                  </p>
                )}
              </div>
            </section>
          ))}
        </article>
      </main>
      <LandingFooter />
    </div>
  );
}
