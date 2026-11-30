import { useCallback, useEffect, useRef, useState } from 'react';

function prefersReducedMotion(): boolean {
  return typeof window !== 'undefined' && Boolean(window.matchMedia?.('(prefers-reduced-motion: reduce)').matches);
}

/**
 * Starts a one-shot animation the first time the element is mostly on screen.
 * `run` counts plays (0 = not started yet), so `replay()` can restart it.
 * With reduced motion (or no IntersectionObserver) `reduced` is true: show the end state, no animation.
 */
export function usePlayOnView<T extends Element>(threshold = 0.4) {
  const ref = useRef<T | null>(null);
  const [reduced] = useState(prefersReducedMotion);
  const [run, setRun] = useState(0);

  useEffect(() => {
    const node = ref.current;
    if (reduced || !node || typeof IntersectionObserver === 'undefined') return;
    const observer = new IntersectionObserver(
      (entries) => {
        if (entries.some((entry) => entry.isIntersecting)) {
          setRun((count) => (count === 0 ? 1 : count));
          observer.disconnect();
        }
      },
      { threshold },
    );
    observer.observe(node);
    return () => observer.disconnect();
  }, [reduced, threshold]);

  const replay = useCallback(() => setRun((count) => count + 1), []);
  return { ref, run, reduced, replay };
}
