import * as React from 'react';
import ReactMarkdown, { type Options } from 'react-markdown';
import remarkGfm from 'remark-gfm';

// Match literal search terms only. Sorting avoids splitting a longer match
// when the user also entered one of its prefixes.
export function matchParts(text: string, term: string): string[] {
  const terms = [...new Set(term.split(/\s+/).filter(Boolean))]
    .sort((a, b) => b.length - a.length)
    .map((s) => s.replace(/[.*+?^$()|[\]\\]/g, '\\$&'));
  return terms.length
    ? text.split(new RegExp('(' + terms.join('|') + ')', 'giu'))
    : [text];
}

export function Highlight({ text, term }: { text: string; term: string }) {
  return (
    <>
      {matchParts(text, term).map((part, i) =>
        i % 2 ? <mark key={i}>{part}</mark> : part,
      )}
    </>
  );
}

// Mark text after Markdown parsing so the term cannot break Markdown syntax
// or inject markup, even when it contains Markdown delimiters or HTML.
type PreviewNode = {
  type: string;
  value?: string;
  children?: PreviewNode[];
};
function markText(node: PreviewNode, term: string) {
  if (!node.children) return;
  node.children = node.children.flatMap((child): PreviewNode[] => {
    if (child.type !== 'text' || !child.value) {
      markText(child, term);
      return [child];
    }
    return matchParts(child.value, term).map((value, i) => {
      const leaf = { type: 'text', value };
      return i % 2
        ? { type: 'element', tagName: 'mark', properties: {}, children: [leaf] }
        : leaf;
    });
  });
}

export const SearchPreview = React.memo(function SearchPreview({
  text,
  term,
}: {
  text: string;
  term: string;
}) {
  const plugins: Options['rehypePlugins'] = term
    ? [() => (tree: unknown) => markText(tree as PreviewNode, term)]
    : [];
  return (
    <div className="pf-markdown">
      <ReactMarkdown
        remarkPlugins={[remarkGfm]}
        rehypePlugins={plugins}
        components={{
          img: ({ alt }) => <span>{alt || '图片'}</span>,
          a: ({ children }) => <span className="pf-link">{children}</span>,
        }}
      >
        {text}
      </ReactMarkdown>
    </div>
  );
});
