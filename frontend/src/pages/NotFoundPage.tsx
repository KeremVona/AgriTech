import { Link } from 'react-router-dom';
import { AppHeader } from '../components/ui/AppHeader.tsx';
import { BUTTON } from '../components/Diagnostics/styles.ts';
import { usePageTitle } from '../hooks/usePageTitle.ts';

/** Shown for any address the app doesn't know, instead of silently jumping to the home page. */
export function NotFoundPage() {
  usePageTitle('Page not found');

  return (
    <div className="ui-page min-h-screen antialiased">
      <AppHeader />
      <main id="main" className="mx-auto flex max-w-xl flex-col items-center px-4 pb-24 pt-24 text-center sm:pt-32">
        <p className="rounded-full bg-ui-warm px-3 py-1 text-[13px] font-medium tabular-nums text-ui-ink-2">404</p>
        <h1 className="mt-5 text-balance text-[34px] font-medium leading-[1.1] tracking-[-0.025em] text-ui-ink sm:text-[44px]">
          This page doesn’t exist
        </h1>
        <p className="mt-3 text-[17px] leading-relaxed text-ui-ink-2">The link may be old, or the address may have a typo.</p>
        <div className="mt-8 flex flex-wrap justify-center gap-3">
          <Link to="/" className={BUTTON.dark}>
            Go home
          </Link>
          <Link to="/map" className={BUTTON.light}>
            Open the field map
          </Link>
        </div>
      </main>
    </div>
  );
}
