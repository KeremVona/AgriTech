import { useEffect } from 'react';

/** Same text as the <title> in index.html. */
export const DEFAULT_TITLE = 'AgriTech — Field map, leaf diagnostics and smart irrigation';

export function pageTitle(title?: string | null): string {
  return title ? `${title} · AgriTech` : DEFAULT_TITLE;
}

/** Sets the browser tab title for the current page (`null` = the site's default title). */
export function usePageTitle(title?: string | null): void {
  useEffect(() => {
    document.title = pageTitle(title);
  }, [title]);
}
