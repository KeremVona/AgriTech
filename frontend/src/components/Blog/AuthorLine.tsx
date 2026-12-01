import { initials, joinNames } from '../../utils/blogPosts.ts';

/** Soft avatar tints; each author keeps the same one. */
const TINTS = ['bg-ui-accent-soft text-ui-accent-hover', 'bg-amber-100 text-amber-800', 'bg-sky-100 text-sky-800', 'bg-rose-100 text-rose-800'];

function tintFor(name: string): string {
  let hash = 0;
  for (const char of name) hash = (hash * 31 + char.codePointAt(0)!) >>> 0;
  return TINTS[hash % TINTS.length];
}

/** Overlapping initial avatars followed by "A and B". */
export function AuthorLine({
  authors,
  size = 'sm',
  className = '',
}: {
  authors: readonly string[];
  size?: 'sm' | 'md';
  className?: string;
}) {
  const avatar = size === 'md' ? 'h-8 w-8 text-xs' : 'h-6 w-6 text-[10px]';
  return (
    <div className={`flex items-center gap-2.5 ${className}`}>
      <span aria-hidden="true" className="flex -space-x-1.5">
        {authors.map((name) => (
          <span key={name} className={`flex shrink-0 items-center justify-center rounded-full font-semibold ring-2 ring-ui-bg ${avatar} ${tintFor(name)}`}>
            {initials(name)}
          </span>
        ))}
      </span>
      <p className={`${size === 'md' ? 'text-sm font-medium text-ui-ink' : 'text-[13px] text-ui-ink-2'}`}>
        <span className="sr-only">By </span>
        {joinNames(authors)}
      </p>
    </div>
  );
}
