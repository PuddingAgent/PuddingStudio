import loader from '@monaco-editor/loader';
import { Alert, Button, Spin, theme } from 'antd';
import React, { useEffect, useRef, useState } from 'react';
import type { Anchor, Fragment } from './patch';

loader.config({
  paths: { vs: '/admin/monaco/vs' },
  'vs/nls': { availableLanguages: { '*': 'zh-cn' } },
});

export function MonacoDiff({
  hunk,
  onSelect,
}: {
  hunk: Fragment;
  onSelect: (a: Anchor) => void;
}) {
  const container = useRef<HTMLDivElement>(null);
  const [state, setState] = useState<'loading' | 'ready' | 'failed'>('loading');
  const { token } = theme.useToken();
  const dark =
    token.colorBgContainer !== '#ffffff' && token.colorBgContainer !== '#fff';
  useEffect(() => {
    let disposed = false;
    const resources: { dispose(): void }[] = [];
    loader
      .init()
      .then(({ editor }) => {
        if (disposed || !container.current) return;
        const diff = editor.createDiffEditor(container.current, {
          readOnly: true,
          originalEditable: false,
          domReadOnly: true,
          renderSideBySide: true,
          useInlineViewWhenSpaceIsLimited: false,
          automaticLayout: true,
          scrollBeyondLastLine: false,
          theme: dark ? 'vs-dark' : 'vs',
          minimap: { enabled: false },
          folding: false,
          renderMarginRevertIcon: false,
          ignoreTrimWhitespace: false,
          links: false,
          contextmenu: false,
          ariaLabel: '只读并排改动',
          fontSize: 13,
          lineNumbersMinChars: 5,
        });
        resources.push(diff);
        const original = editor.createModel(
          hunk.original.lines.join('\n'),
          'plaintext',
        );
        resources.push(original);
        const modified = editor.createModel(
          hunk.modified.lines.join('\n'),
          'plaintext',
        );
        resources.push(modified);
        diff.setModel({ original, modified });
        for (const side of ['original', 'modified'] as const) {
          const pane =
            side === 'original'
              ? diff.getOriginalEditor()
              : diff.getModifiedEditor();
          const { start, lines } = hunk[side];
          pane.updateOptions({
            lineNumbers: (n) => (lines.length ? String(start + n - 1) : ''),
          });
          if (!lines.length) continue;
          const select = () => {
            const selection = pane.getSelection();
            if (!selection || !pane.hasTextFocus()) return;
            const first = selection.startLineNumber;
            const last =
              selection.endLineNumber -
              (selection.endColumn === 1 && selection.endLineNumber > first
                ? 1
                : 0);
            if (last <= lines.length)
              onSelect({
                side,
                start: start + first - 1,
                end: start + last - 1,
              });
          };
          resources.push(
            pane.onDidChangeCursorSelection(select),
            pane.onMouseUp(select),
          );
        }
        setState('ready');
      })
      .catch(() => {
        if (!disposed) setState('failed');
      });
    return () => {
      disposed = true;
      for (const item of resources) item.dispose();
    };
  }, [hunk, onSelect, dark]);
  return (
    <>
      {state === 'loading' && <Spin aria-label="正在打开并排视图" />}
      {state === 'failed' && (
        <Alert
          type="warning"
          message="并排视图加载失败，可展开下方原始改动。"
          action={
            <Button size="small" onClick={() => window.location.reload()}>
              重新加载页面
            </Button>
          }
        />
      )}
      <div
        ref={container}
        className="ps-git-editor"
        hidden={state === 'failed'}
      />
    </>
  );
}
