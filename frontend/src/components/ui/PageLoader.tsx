/** Full-page loading state while a page's code downloads. Fades in late, so fast loads show nothing. */
export function PageLoader({ label }: { label: string }) {
  return (
    <div className="ui-page flex min-h-screen items-center justify-center" role="status" aria-live="polite">
      <div className="ui-delayed-fade flex flex-col items-center gap-3">
        <span
          aria-hidden="true"
          className="h-6 w-6 animate-spin rounded-full border-2 border-ui-warm-strong border-t-ui-accent motion-reduce:animate-none"
        />
        <span className="text-sm text-ui-ink-3">Loading {label}…</span>
      </div>
    </div>
  );
}
