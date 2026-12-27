import Prism from 'prismjs';
import React, { useEffect, useMemo, useRef } from 'react';
import { createStyles } from 'antd-style';
import type { ResourceAnchor } from '../references/resourceRef';

export const LINE_HEIGHT = 22;
const PAD_TOP = 8;

export interface LineRange {
  startLine: number;
  endLine: number;
}

const useStyles = createStyles(({ css }) => ({
  scroll: css`
    height: 100%;
    overflow: auto;
    background: #0d1117;
    color: #e6edf3;
  `,
  row: css`
    display: flex;
    min-width: max-content;
    font: 13px/${LINE_HEIGHT}px 'Cascadia Code', Consolas, monospace;
    tab-size: 4;
  `,
  gutter: css`
    position: sticky;
    left: 0;
    z-index: 2;
    flex: none;
    padding: ${PAD_TOP}px 0;
    background: #0d1117;
    border-right: 1px solid #30363d;
    user-select: none;
    outline: none;
    &:focus-visible {
      box-shadow: inset 0 0 0 2px #388bfd;
    }
  `,
  lineNo: css`
    display: block;
    min-width: 3.6em;
    height: ${LINE_HEIGHT}px;
    padding: 0 10px;
    text-align: right;
    color: #a1acb9;
    cursor: pointer;
    &:hover {
      color: #e6edf3;
    }
    &[data-selected='true'] {
      color: #58a6ff;
      background: rgba(56, 139, 253, 0.25);
    }
    &[data-anchor='true'] {
      color: #d29922;
    }
  `,
  body: css`
    position: relative;
    flex: 1;
    padding: ${PAD_TOP}px 16px;
    pre,
    code {
      margin: 0;
      padding: 0;
      background: transparent;
      font: inherit;
      line-height: ${LINE_HEIGHT}px;
      white-space: pre;
    }
  `,
  band: css`
    position: absolute;
    left: 0;
    right: 0;
    pointer-events: none;
    &[data-kind='anchor'] {
      background: rgba(210, 153, 34, 0.18);
      border-left: 2px solid #d29922;
    }
    &[data-kind='selection'] {
      background: rgba(56, 139, 253, 0.2);
      border-left: 2px solid #388bfd;
    }
  `,
}));

/**
 * 带行号栏的只读源码视图：点击行号选中，Shift 点击扩展，方向键移动。
 * 锚点行段以琥珀色高亮并滚动到可视区，选区以蓝色高亮。
 */
export function SelectableLines({
  content,
  language,
  anchor,
  selectable,
  range,
  onRange,
  scrollToken,
  startLine = 1,
}: {
  content: string;
  startLine?: number;
  language?: string;
  anchor?: ResourceAnchor;
  selectable: boolean;
  range?: LineRange | null;
  onRange?: (range: LineRange | null) => void;
  /** 同一锚点重复点击引用芯片时重新定位。 */
  scrollToken?: number;
}) {
  const { styles } = useStyles();
  const scroll = useRef<HTMLDivElement>(null);
  const code = useRef<HTMLElement>(null);
  const lines = useMemo(() => content.split('\n'), [content]);
  const lastLine = startLine + lines.length - 1;
  const grammar =
    language && Object.hasOwn(Prism.languages, language)
      ? Prism.languages[language]
      : undefined;
  const highlight =
    content.length <= 100_000 && !!grammar && typeof grammar === 'object';
  useEffect(() => {
    if (code.current && highlight) Prism.highlightElement(code.current);
  }, [content, language, highlight]);

  const anchorStart = anchor?.startLine;
  const anchorEnd = anchor?.endLine ?? anchor?.startLine;
  useEffect(() => {
    const el = scroll.current;
    if (!el || !anchorStart) return;
    el.scrollTop = Math.max(0, (anchorStart - startLine) * LINE_HEIGHT - 80);
  }, [anchorStart, content, scrollToken, startLine]);

  const pick = (line: number, extend: boolean) => {
    if (!selectable || !onRange) return;
    if (extend && range) {
      const from = Math.min(range.startLine, line);
      const to = Math.max(range.endLine, line);
      onRange({ startLine: from, endLine: to });
    } else if (range && range.startLine === line && range.endLine === line) {
      onRange(null);
    } else {
      onRange({ startLine: line, endLine: line });
    }
  };
  const band = (start: number, end: number, kind: 'anchor' | 'selection') => (
    <div
      key={kind}
      className={styles.band}
      data-kind={kind}
      data-testid={`line-band-${kind}`}
      style={{
        top: PAD_TOP + (start - startLine) * LINE_HEIGHT,
        height: (end - start + 1) * LINE_HEIGHT,
      }}
    />
  );
  return (
    <div className={styles.scroll} ref={scroll} data-testid="selectable-lines">
      <div className={styles.row}>
        <div
          className={styles.gutter}
          role={selectable ? 'group' : undefined}
          aria-label={selectable ? '行号，点击选择代码行' : undefined}
          tabIndex={selectable ? 0 : undefined}
          onClick={(event) => {
            const target = (event.target as HTMLElement).closest<HTMLElement>(
              '[data-line]',
            );
            if (target) pick(Number(target.dataset.line), event.shiftKey);
          }}
          onKeyDown={(event) => {
            if (!selectable || !onRange) return;
            const current = range?.endLine ?? startLine - 1;
            if (event.key === 'Escape') onRange(null);
            else if (event.key === 'ArrowDown' || event.key === 'ArrowUp') {
              event.preventDefault();
              const next = Math.min(
                lastLine,
                Math.max(
                  startLine,
                  current + (event.key === 'ArrowDown' ? 1 : -1),
                ),
              );
              pick(next, event.shiftKey);
            }
          }}
        >
          {lines.map((_, index) => {
            const n = index + startLine;
            return (
              <span
                key={n}
                className={styles.lineNo}
                data-line={n}
                data-selected={
                  !!range && n >= range.startLine && n <= range.endLine
                }
                data-anchor={
                  !!anchorStart &&
                  n >= anchorStart &&
                  n <= (anchorEnd ?? anchorStart)
                }
              >
                {n}
              </span>
            );
          })}
        </div>
        <div className={styles.body}>
          {anchorStart && band(anchorStart, anchorEnd ?? anchorStart, 'anchor')}
          {range && band(range.startLine, range.endLine, 'selection')}
          <pre>
            <code
              ref={code}
              className={highlight ? `language-${language}` : undefined}
            >
              {content}
            </code>
          </pre>
        </div>
      </div>
    </div>
  );
}
