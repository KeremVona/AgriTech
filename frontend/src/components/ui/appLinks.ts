export interface SiteLink {
  to: string;
  label: string;
}

/** The app's tools. */
export const APP_LINKS: readonly SiteLink[] = [
  { to: '/map', label: 'Field map' },
  { to: '/diagnostics', label: 'Leaf diagnostics' },
  { to: '/disease-progression', label: 'Disease progression' },
];

/** Pages about the project. */
export const INFO_LINKS: readonly SiteLink[] = [
  { to: '/blog', label: 'Blog' },
  { to: '/about', label: 'About' },
];

/** Every link in the top bar, in order. Shared by the site header and the field map header. */
export const SITE_LINKS: readonly SiteLink[] = [...APP_LINKS, ...INFO_LINKS];
