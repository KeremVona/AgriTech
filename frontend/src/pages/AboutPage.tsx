import { Fragment } from 'react';
import { LandingFooter } from '../components/Landing/LandingFooter.tsx';
import { Link } from 'react-router-dom';
import { AppHeader } from '../components/ui/AppHeader.tsx';
import { BUTTON } from '../components/Diagnostics/styles.ts';
import { Reveal } from '../components/Landing/primitives.tsx';
import { ABOUT_INTRO, ABOUT_LINKS, ARCHITECTURE, STACK, STATS, TEAM, TIMELINE } from '../content/about.ts';
import type { PhaseStatus, TeamMember } from '../content/about.ts';
import { usePageTitle } from '../hooks/usePageTitle.ts';
import { initials } from '../utils/blogPosts.ts';

const STATUS_STYLE: Record<PhaseStatus, string> = {
  Done: 'bg-ui-accent-soft text-ui-accent-hover',
  'In review': 'bg-amber-50 text-amber-800',
  Planned: 'bg-ui-warm text-ui-ink-2',
};

const TINTS = ['bg-ui-accent-soft text-ui-accent-hover', 'bg-amber-100 text-amber-800', 'bg-sky-100 text-sky-800'] as const;

function MemberCard({ member, tint }: { member: TeamMember; tint: string }) {
  return (
    <article className="flex h-full flex-col rounded-2xl border border-ui-line bg-ui-bg p-6">
      <div className="flex items-center gap-4">
        <span aria-hidden="true" className={`flex h-14 w-14 shrink-0 items-center justify-center rounded-full text-lg font-semibold ${tint}`}>
          {initials(member.name)}
        </span>
        <div className="min-w-0">
          <h3 className="text-lg font-medium text-ui-ink">{member.name}</h3>
          <p className="text-sm text-ui-ink-3">{member.role}</p>
        </div>
      </div>
      <p className="mt-4 text-[15px] leading-relaxed text-ui-ink-2">{member.summary}</p>
      <ul role="list" className="mt-4 space-y-2 text-sm leading-snug text-ui-ink-2">
        {member.built.map((item) => (
          <li key={item} className="flex gap-2">
            <span aria-hidden="true" className="mt-[7px] h-1.5 w-1.5 shrink-0 rounded-full bg-ui-accent" />
            {item}
          </li>
        ))}
      </ul>
      {member.links.length > 0 && (
        <div className="mt-auto flex flex-wrap gap-2 pt-5">
          {member.links.map((link) => (
            <a key={link.href} href={link.href} target="_blank" rel="noreferrer" className={`${BUTTON.outline} min-h-9 px-4 text-sm`}>
              {link.label}
              <span className="sr-only"> profile of {member.name} (opens in a new tab)</span>
            </a>
          ))}
        </div>
      )}
    </article>
  );
}

/** /about: who built AgriTech, what it is made of, and where the project stands. */
export function AboutPage() {
  usePageTitle('About');

  return (
    <div className="ui-page min-h-screen antialiased">
      <a
        href="#main"
        className="sr-only focus:not-sr-only focus:fixed focus:left-4 focus:top-4 focus:z-50 focus:rounded-md focus:bg-ui-ink focus:px-3 focus:py-2 focus:text-white"
      >
        Skip to content
      </a>
      <AppHeader />

      <main id="main" className="mx-auto max-w-6xl px-4 pb-24 pt-14 sm:px-6 sm:pt-20">
        <header className="mx-auto max-w-3xl text-center">
          <p className="text-sm font-medium text-ui-accent-hover">About</p>
          <h1 className="mt-3 text-balance text-[38px] font-medium leading-[1.06] tracking-[-0.03em] text-ui-ink sm:text-[56px]">{ABOUT_INTRO.title}</h1>
          <p className="mx-auto mt-5 max-w-2xl text-[17px] leading-relaxed text-ui-ink-2">{ABOUT_INTRO.body}</p>
        </header>

        <dl className="mx-auto mt-12 grid max-w-4xl grid-cols-2 gap-3 sm:grid-cols-4">
          {STATS.map((stat) => (
            <div key={stat.label} className="rounded-2xl bg-ui-warm px-4 py-5 text-center">
              <dd className="text-3xl font-semibold tracking-[-0.02em] text-ui-ink">{stat.value}</dd>
              <dt className="mt-1 text-[13px] text-ui-ink-2">{stat.label}</dt>
            </div>
          ))}
        </dl>

        <section aria-labelledby="team-title" className="mt-24">
          <Reveal>
            <h2 id="team-title" className="text-center text-[28px] font-medium tracking-[-0.02em] text-ui-ink sm:text-4xl">
              The team
            </h2>
          </Reveal>
          <Reveal>
            <div className="mx-auto mt-10 grid max-w-6xl gap-4 md:grid-cols-2 lg:grid-cols-3">
              {TEAM.map((member, index) => (
                <MemberCard key={member.name} member={member} tint={TINTS[index % TINTS.length]} />
              ))}
            </div>
          </Reveal>
        </section>

        <section aria-labelledby="architecture-title" className="mt-24">
          <Reveal>
            <h2 id="architecture-title" className="text-center text-[28px] font-medium tracking-[-0.02em] text-ui-ink sm:text-4xl">
              How it fits together
            </h2>
            <p className="mx-auto mt-4 max-w-xl text-center text-[17px] leading-relaxed text-ui-ink-2">
              One web app, two services, a spatial database and a message broker for the field devices.
            </p>
          </Reveal>
          <Reveal>
            <div className="mt-10 rounded-3xl bg-ui-warm p-5 sm:p-10">
              <ol role="list" className="flex flex-col items-stretch gap-3 lg:flex-row lg:items-center lg:justify-center">
                {ARCHITECTURE.map((column, index) => (
                  <Fragment key={column.column}>
                    {index > 0 && (
                      <li aria-hidden="true" className="flex justify-center text-ui-ink-3">
                        <svg viewBox="0 0 24 24" className="h-5 w-5 rotate-90 lg:rotate-0">
                          <path d="M4 12h15m-5-5 5 5-5 5" fill="none" stroke="currentColor" strokeWidth="1.75" strokeLinecap="round" strokeLinejoin="round" />
                        </svg>
                      </li>
                    )}
                    <li className="lg:min-w-52">
                      <p className="mb-2 text-center text-xs font-medium text-ui-ink-3">{column.column}</p>
                      <ul role="list" className="flex flex-col gap-2">
                        {column.nodes.map((node) => (
                          <li key={node.title} className="rounded-xl border border-ui-line bg-ui-bg px-4 py-3 text-center shadow-[0_1px_2px_rgba(0,0,0,0.04)]">
                            <span className="block text-sm font-medium text-ui-ink">{node.title}</span>
                            <span className="mt-0.5 block text-xs text-ui-ink-2">{node.detail}</span>
                          </li>
                        ))}
                      </ul>
                    </li>
                  </Fragment>
                ))}
              </ol>
            </div>
          </Reveal>
        </section>

        <section aria-labelledby="stack-title" className="mt-24">
          <Reveal>
            <h2 id="stack-title" className="text-center text-[28px] font-medium tracking-[-0.02em] text-ui-ink sm:text-4xl">
              What it is made of
            </h2>
          </Reveal>
          <Reveal>
            <div className="mx-auto mt-10 grid max-w-4xl gap-8 sm:grid-cols-2">
              {STACK.map((group) => (
                <div key={group.group} className="border-t border-ui-line pt-4">
                  <h3 className="text-sm font-medium text-ui-ink">{group.group}</h3>
                  <ul role="list" className="mt-3 flex flex-wrap gap-1.5">
                    {group.items.map((item) => (
                      <li key={item} className="rounded-full border border-ui-line bg-ui-bg px-3 py-1 text-[13px] text-ui-ink-2">
                        {item}
                      </li>
                    ))}
                  </ul>
                </div>
              ))}
            </div>
          </Reveal>
        </section>

        <section aria-labelledby="timeline-title" className="mt-24">
          <Reveal>
            <h2 id="timeline-title" className="text-center text-[28px] font-medium tracking-[-0.02em] text-ui-ink sm:text-4xl">
              Where we are
            </h2>
          </Reveal>
          <Reveal>
            <ol role="list" className="mx-auto mt-10 max-w-2xl">
              {TIMELINE.map((step, index) => (
                <li key={step.phase} className="relative flex gap-4 pb-6 last:pb-0">
                  {index < TIMELINE.length - 1 && <span aria-hidden="true" className="absolute left-[7px] top-5 h-full w-px bg-ui-line-strong" />}
                  <span
                    aria-hidden="true"
                    className={`relative mt-1.5 h-[15px] w-[15px] shrink-0 rounded-full border-2 ${
                      step.status === 'Done' ? 'border-ui-accent bg-ui-accent' : step.status === 'In review' ? 'border-amber-500 bg-ui-bg' : 'border-ui-line-strong bg-ui-bg'
                    }`}
                  />
                  <div className="flex min-w-0 flex-1 flex-wrap items-baseline justify-between gap-x-4 gap-y-1">
                    <p className="text-[15px] text-ui-ink">
                      <span className="text-ui-ink-3">{step.phase} · </span>
                      {step.title}
                    </p>
                    <span className={`rounded-full px-2.5 py-0.5 text-xs font-medium ${STATUS_STYLE[step.status]}`}>{step.status}</span>
                  </div>
                </li>
              ))}
            </ol>
          </Reveal>
        </section>

        <section aria-labelledby="cta-title" className="mt-24 text-center">
          <h2 id="cta-title" className="text-[28px] font-medium tracking-[-0.02em] text-ui-ink sm:text-4xl">
            See it for yourself.
          </h2>
          <div className="mt-6 flex flex-wrap justify-center gap-2.5">
            <Link to="/map" className={BUTTON.dark}>
              Open the app
            </Link>
            <a href={ABOUT_LINKS.repository} target="_blank" rel="noreferrer" className={BUTTON.light}>
              Read the code
              <span className="sr-only"> on GitHub (opens in a new tab)</span>
            </a>
            <Link to="/blog" className={BUTTON.outline}>
              Read the blog
            </Link>
          </div>
        </section>
      </main>
      <LandingFooter />
    </div>
  );
}
