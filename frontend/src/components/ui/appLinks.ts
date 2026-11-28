/** Main sections of the app, shared by the app header and the field map header. */
export const APP_LINKS = [
  { to: '/map', label: 'Field map', short: 'Map' },
  { to: '/diagnostics', label: 'Leaf diagnostics', short: 'Diagnose' },
  { to: '/disease-progression', label: 'Disease progression', short: 'Progression' },
  { to: '/blog', label: 'Blog', short: 'Blog' },
] as const;
