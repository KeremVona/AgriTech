import { Link } from 'react-router-dom';
import { BLOG_POSTS } from '../../content/blogPosts.ts';
import { Reveal, SectionHeading } from '../Landing/primitives.tsx';
import { PostCard } from './PostCard.tsx';

/**
 * Landing page teaser with the newest posts. Loaded lazily so the post text stays out of the landing bundle,
 * and renders nothing until there is a published post.
 */
export default function LatestPosts() {
  const posts = BLOG_POSTS.slice(0, 3);
  if (posts.length === 0) return null;

  return (
    <section id="blog" aria-labelledby="latest-posts-title" className="scroll-mt-20 px-4 py-20 sm:px-6 sm:py-24">
      <div className="mx-auto max-w-6xl">
        <Reveal>
          <SectionHeading id="latest-posts-title">From the blog.</SectionHeading>
          <p className="mx-auto mt-4 max-w-xl text-center text-[17px] leading-relaxed text-ui-ink-2">
            Notes from building AgriTech: the models, the maps and the field data.
          </p>
        </Reveal>
        <Reveal>
          <ul role="list" className={`mt-12 grid gap-x-8 gap-y-12 ${posts.length > 1 ? 'sm:grid-cols-2' : 'mx-auto max-w-md'} ${posts.length > 2 ? 'lg:grid-cols-3' : ''}`}>
            {posts.map((post) => (
              <li key={post.slug}>
                <PostCard post={post} />
              </li>
            ))}
          </ul>
          <p className="mt-10 text-center">
            <Link
              to="/blog"
              className="inline-flex min-h-11 items-center gap-1.5 rounded-full px-4 text-[15px] font-medium text-ui-accent-hover hover:text-ui-ink focus-visible:outline-2 focus-visible:outline-ui-accent"
            >
              All posts
              <span aria-hidden="true">→</span>
            </Link>
          </p>
        </Reveal>
      </div>
    </section>
  );
}
