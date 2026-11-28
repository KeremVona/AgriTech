import { useMemo } from 'react';
import { marked } from 'marked';
import './blog.css';

/** Gives every h2/h3 an id (so sections can be linked) and a "#" link that shows on hover. */
function addHeadingAnchors(html: string): string {
  const used = new Set<string>();
  return html.replace(/<h([23])>([\s\S]*?)<\/h\1>/g, (_match, level: string, inner: string) => {
    const base =
      inner
        .replace(/<[^>]+>/g, '')
        .replace(/&[a-z0-9#]+;/gi, '')
        .toLowerCase()
        .replace(/[^a-z0-9]+/g, '-')
        .replace(/^-|-$/g, '') || 'section';
    let id = base;
    for (let n = 2; used.has(id); n += 1) id = `${base}-${n}`;
    used.add(id);
    return `<h${level} id="${id}">${inner}<a class="blog-anchor" href="#${id}" aria-label="Link to this section">#</a></h${level}>`;
  });
}

/** Renders a post's Markdown. Posts are our own repository files, so the HTML is trusted. */
export function MarkdownBody({ markdown }: { markdown: string }) {
  const html = useMemo(() => {
    const raw = marked.parse(markdown, { gfm: true, async: false });
    return addHeadingAnchors(raw)
      .replace(/<table>/g, '<div class="blog-table"><table>')
      .replace(/<\/table>/g, '</table></div>')
      .replace(/<a href="(https?:\/\/[^"]+)"/g, '<a href="$1" target="_blank" rel="noreferrer"');
  }, [markdown]);

  return <div className="blog-prose" dangerouslySetInnerHTML={{ __html: html }} />;
}
