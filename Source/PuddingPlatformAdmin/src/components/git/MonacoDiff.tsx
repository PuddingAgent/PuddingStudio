import loader from '@monaco-editor/loader';
import { Alert, theme } from 'antd';
import type { editor } from 'monaco-editor';
import React, { useEffect, useRef, useState } from 'react';
import { GitListSkeleton } from './GitRead';
import { type Anchor, type Fragment, anchorFor, patchModel } from './patch';

loader.config({
  paths: { vs: new URL('/admin/monaco/vs', window.location.href).href },
  'vs/nls': { availableLanguages: { '*': 'zh-cn' } },
});

const languages: Record<string, string> = {
  ts: 'typescript',
  tsx: 'typescript',
  mts: 'typescript',
  js: 'javascript',
  jsx: 'javascript',
  mjs: 'javascript',
  cjs: 'javascript',
  cs: 'csharp',
  json: 'json',
  md: 'markdown',
  mdx: 'markdown',
  less: 'less',
  css: 'css',
  scss: 'scss',
  html: 'html',
  htm: 'html',
  xml: 'xml',
  xaml: 'xml',
  csproj: 'xml',
  props: 'xml',
  py: 'python',
  yml: 'yaml',
  yaml: 'yaml',
  sql: 'sql',
  ps1: 'powershell',
  sh: 'shell',
  bash: 'shell',
  go: 'go',
  rs: 'rust',
  java: 'java',
  cpp: 'cpp',
  c: 'c',
  h: 'cpp',
};
export function languageFromPath(path: string) {
  const ext = path.split('.').pop()?.toLowerCase() ?? '';
  return Object.hasOwn(languages, ext) ? languages[ext] : 'plaintext';
}

export function MonacoDiff({
  hunks,
  path,
  sideBySide,
  onSelect,
  editorRef,
}: {
  hunks: Fragment[];
  path: string;
  sideBySide: boolean;
  editorRef: React.RefObject<editor.IStandaloneDiffEditor | null>;
  onSelect: (a?: Anchor) => void;
}) {
  const container = useRef<HTMLDivElement>(null);
  const [state, setState] = useState<'loading' | 'ready' | 'failed'>('loading');
  const { token } = theme.useToken();
  const dark =
    token.colorBgContainer !== '#ffffff' && token.colorBgContainer !== '#fff';
  const layout = useRef(sideBySide);
  useEffect(() => {
    layout.current = sideBySide;
    editorRef.current?.updateOptions({ renderSideBySide: sideBySide });
  }, [sideBySide, editorRef]);
  useEffect(() => {
    let disposed = false;
    const resources: { dispose(): void }[] = [];
    setState('loading');
    loader
      .init()
      .then(({ editor }) => {
        if (disposed || !container.current) return;
        const diff = editor.createDiffEditor(container.current, {
          readOnly: true,
          originalEditable: false,
          domReadOnly: true,
          renderSideBySide: layout.current,
          useInlineViewWhenSpaceIsLimited: true,
          // Monaco uses <= for this setting. The Studio split starts at 760px.
          renderSideBySideInlineBreakpoint: 759,
          hideUnchangedRegions: { enabled: true, contextLineCount: 3 },
          automaticLayout: true,
          scrollBeyondLastLine: false,
          theme: dark ? 'vs-dark' : 'vs',
          minimap: { enabled: false },
          folding: false,
          renderMarginRevertIcon: false,
          ignoreTrimWhitespace: false,
          // Navigating immediately after a change jump can leave a word lookup
          // pending while Monaco disposes the previous model.
          occurrencesHighlight: 'off',
          links: false,
          contextmenu: false,
          ariaLabel: '只读文件改动',
          fontSize: 13,
          lineNumbersMinChars: 4,
          scrollbar: { verticalScrollbarSize: 7, horizontalScrollbarSize: 7 },
        });
        resources.push(diff);
        editorRef.current = diff;
        const language = languageFromPath(path);
        const models = {
          original: patchModel(hunks, 'original'),
          modified: patchModel(hunks, 'modified'),
        };
        const original = editor.createModel(models.original.text, language);
        resources.push(original);
        const modified = editor.createModel(models.modified.text, language);
        resources.push(modified);
        diff.setModel({ original, modified });
        for (const side of ['original', 'modified'] as const) {
          const pane =
            side === 'original'
              ? diff.getOriginalEditor()
              : diff.getModifiedEditor();
          const { numbers } = models[side];
          pane.updateOptions({
            lineNumbers: (n) => String(numbers[n - 1] ?? ''),
          });
          const select = () => {
            const selection = pane.getSelection();
            if (!selection || !pane.hasTextFocus()) return;
            const first = selection.startLineNumber;
            const last =
              selection.endLineNumber -
              (selection.endColumn === 1 && selection.endLineNumber > first
                ? 1
                : 0);
            onSelect(anchorFor(numbers, side, first, last));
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
      editorRef.current = null;
      for (const item of resources) item.dispose();
    };
  }, [hunks, path, onSelect, dark, editorRef]);
  return (
    <>
      {state === 'loading' && <GitListSkeleton />}
      {state === 'failed' && (
        <Alert
          type="warning"
          message="代码视图加载失败，可展开下方原始改动。"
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
