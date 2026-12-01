import { useEffect, useRef, useState } from 'react';
import { Link, NavLink, useLocation } from 'react-router-dom';
import { LeafMark } from '../Landing/primitives.tsx';
import { APP_LINKS, INFO_LINKS } from './appLinks.ts';
import type { SiteLink } from './appLinks.ts';

const linkClass = ({ isActive }: { isActive: boolean }) =>
  `block whitespace-nowrap rounded-md px-2.5 py-1.5 text-sm transition-colors focus-visible:outline-2 focus-visible:outline-ui-accent ${
    isActive ? 'bg-ui-warm font-medium text-ui-ink' : 'text-ui-ink-2 hover:bg-ui-warm hover:text-ui-ink'
  }`;

const menuLinkClass = ({ isActive }: { isActive: boolean }) =>
  `flex min-h-11 items-center rounded-lg px-3 text-[15px] transition-colors focus-visible:outline-2 focus-visible:outline-ui-accent ${
    isActive ? 'bg-ui-warm font-medium text-ui-ink' : 'text-ui-ink-2 hover:bg-ui-warm hover:text-ui-ink'
  }`;

function LinkGroup({ links, mobile }: { links: readonly SiteLink[]; mobile?: boolean }) {
  return (
    <>
      {links.map((link) => (
        <li key={link.to}>
          <NavLink to={link.to} className={mobile ? menuLinkClass : linkClass}>
            {link.label}
          </NavLink>
        </li>
      ))}
    </>
  );
}

/**
 * The one top bar for every page except the full-screen field map (which reuses the same links).
 * Wide screens show the links inline; phones get a menu button.
 */
export function AppHeader() {
  const [scrolled, setScrolled] = useState(false);
  const [open, setOpen] = useState(false);
  const { pathname } = useLocation();
  const headerRef = useRef<HTMLElement>(null);
  const buttonRef = useRef<HTMLButtonElement>(null);
  const [menuPath, setMenuPath] = useState(pathname);

  // Close the menu after navigating.
  if (menuPath !== pathname) {
    setMenuPath(pathname);
    setOpen(false);
  }

  useEffect(() => {
    const update = () => setScrolled(window.scrollY > 8);
    update();
    window.addEventListener('scroll', update, { passive: true });
    return () => window.removeEventListener('scroll', update);
  }, []);

  useEffect(() => {
    if (!open) return;
    const onKey = (event: KeyboardEvent) => {
      if (event.key === 'Escape') {
        setOpen(false);
        buttonRef.current?.focus();
      }
    };
    const onPointer = (event: PointerEvent) => {
      if (!headerRef.current?.contains(event.target as Node)) setOpen(false);
    };
    document.addEventListener('keydown', onKey);
    document.addEventListener('pointerdown', onPointer);
    return () => {
      document.removeEventListener('keydown', onKey);
      document.removeEventListener('pointerdown', onPointer);
    };
  }, [open]);

  return (
    <header
      ref={headerRef}
      className={`sticky top-0 z-40 border-b bg-ui-bg/85 backdrop-blur-md transition-colors duration-200 ${
        scrolled || open ? 'border-ui-line' : 'border-transparent'
      }`}
    >
      <nav aria-label="Main" className="mx-auto flex h-14 max-w-6xl items-center gap-4 px-4 sm:px-6">
        <Link to="/" className="flex shrink-0 items-center gap-2 rounded-md text-ui-ink focus-visible:outline-2 focus-visible:outline-ui-accent">
          <LeafMark className="h-6 w-6" />
          <span className="font-semibold tracking-tight">AgriTech</span>
        </Link>

        <ul role="list" className="-mr-2 ml-auto hidden items-center gap-0.5 md:flex">
          <LinkGroup links={APP_LINKS} />
          <li aria-hidden="true" className="mx-2 h-5 w-px bg-ui-line" />
          <LinkGroup links={INFO_LINKS} />
        </ul>

        <button
          ref={buttonRef}
          type="button"
          aria-expanded={open}
          aria-controls="site-menu"
          onClick={() => setOpen((value) => !value)}
          className="-mr-2 ml-auto flex h-10 w-10 items-center justify-center rounded-md text-ui-ink transition-colors hover:bg-ui-warm focus-visible:outline-2 focus-visible:outline-ui-accent md:hidden"
        >
          <span className="sr-only">{open ? 'Close menu' : 'Open menu'}</span>
          <svg viewBox="0 0 24 24" className="h-5 w-5" aria-hidden="true">
            {open ? (
              <path d="M6 6l12 12M18 6 6 18" fill="none" stroke="currentColor" strokeWidth="1.8" strokeLinecap="round" />
            ) : (
              <path d="M4 7h16M4 12h16M4 17h16" fill="none" stroke="currentColor" strokeWidth="1.8" strokeLinecap="round" />
            )}
          </svg>
        </button>
      </nav>

      {open && (
        <div id="site-menu" className="border-t border-ui-line bg-ui-bg px-4 pb-4 pt-2 shadow-[0_12px_24px_rgba(0,0,0,0.06)] md:hidden">
          <ul role="list" className="flex flex-col gap-0.5">
            <LinkGroup links={APP_LINKS} mobile />
            <li aria-hidden="true" className="my-1.5 h-px bg-ui-line" />
            <LinkGroup links={INFO_LINKS} mobile />
          </ul>
        </div>
      )}
    </header>
  );
}
