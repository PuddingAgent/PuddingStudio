import {
  defaultKeymap,
  history,
  historyKeymap,
  markdown,
  markdownLanguage,
  HighlightStyle,
  syntaxHighlighting,
  tags,
  openSearchPanel,
  searchKeymap,
  Annotation,
  Compartment,
  EditorState,
  Transaction,
  EditorView,
  keymap,
  placeholder,
} from './codeMirror';
import { theme } from 'antd';
import React, { useLayoutEffect, useRef, useState } from 'react';
import { useThemeMode } from '@/components/ThemeMode';
import { editorCompletions, runEditorAction } from './editorCommands';
import { EditorToolbar } from './EditorToolbar';
import type { PuddingMarkdownEditorProps, ViewMode } from './editorTypes';
import { RichMarkdown } from './RichMarkdown';
import { ImagePicker, ImageUploads, UploadStatus } from './UploadFeedback';
import { useOptimisticImageUpload } from './useOptimisticImageUpload';
import './editor.less';

// The default highlighter uses fixed dark colours, including fenced-code info.
const markdownStyle = HighlightStyle.define([
  { tag: tags.heading, color: 'var(--pm-accent)', fontWeight: 'bold' },
  { tag: tags.strong, fontWeight: 'bold' },
  { tag: tags.emphasis, fontStyle: 'italic' },
  { tag: tags.strikethrough, textDecoration: 'line-through' },
  {
    tag: [tags.link, tags.url],
    color: 'var(--pm-accent)',
    textDecoration: 'underline',
  },
  {
    tag: [tags.meta, tags.comment, tags.processingInstruction],
    color: 'var(--pm-dim)',
  },
  {
    tag: [tags.monospace, tags.labelName, tags.keyword, tags.atom],
    color: 'var(--pm-accent)',
  },
]);

const external = Annotation.define<boolean>();
const settings = new Compartment();

function editorOptions(
  disabled: boolean,
  dark: boolean,
  hint: string,
  label: string,
) {
  return [
    EditorState.readOnly.of(disabled),
    EditorView.editable.of(!disabled),
    EditorView.contentAttributes.of({
      'aria-label': label,
      'aria-multiline': 'true',
    }),
    EditorView.theme({}, { dark }),
    placeholder(hint),
  ];
}

// Mirror the scroll ratio in either direction. Ignore the resulting programmatic
// scroll event, including the browser's subpixel rounding at the end of a pane.
function linkPanes(editor: HTMLElement, preview: HTMLElement) {
  const synced = new WeakMap<HTMLElement, number>();
  function sync(source: HTMLElement, target: HTMLElement) {
    const previous = synced.get(source);
    synced.delete(source);
    if (previous !== undefined && Math.abs(previous - source.scrollTop) < 1)
      return;
    const extent = source.scrollHeight - source.clientHeight;
    if (extent <= 0) return;
    target.scrollTop =
      (source.scrollTop / extent) * (target.scrollHeight - target.clientHeight);
    synced.set(target, target.scrollTop);
  }
  const forward = () => sync(editor, preview);
  const backward = () => sync(preview, editor);
  editor.addEventListener('scroll', forward);
  preview.addEventListener('scroll', backward);
  forward();
  return () => {
    editor.removeEventListener('scroll', forward);
    preview.removeEventListener('scroll', backward);
  };
}

export default function CodeMirrorMarkdownCore(
  props: PuddingMarkdownEditorProps,
) {
  const {
    workspaceId,
    value = '',
    maxLength = 32000,
    disabled = false,
    variant = 'workbench',
    placeholder: hint = '输入 / 插入图片、表格或图表',
    label = 'Markdown 正文',
  } = props;
  const compact = variant === 'compact';
  const { isDark } = useThemeMode();
  const { token } = theme.useToken();
  const [mode, setMode] = useState<ViewMode>(
    props.defaultViewMode ?? (compact ? 'edit' : 'split'),
  );
  const [full, setFull] = useState(false);
  const [small, setNarrow] = useState(false);
  const [drag, setDrag] = useState('');
  const [limit, setLimit] = useState(false);
  const root = useRef<HTMLDivElement>(null);
  const host = useRef<HTMLDivElement>(null);
  const preview = useRef<HTMLDivElement>(null);
  const view = useRef<EditorView | null>(null);
  const narrow = small || (!!props.singlePane && !full);
  const active = narrow && mode === 'split' ? 'edit' : mode;
  const uploads = useOptimisticImageUpload({
    ...props,
    value,
    read() {
      const state = view.current!.state;
      const { from, to } = state.selection.main;
      return { text: state.doc.toString(), from, to };
    },
    apply(changes, selectEnd) {
      const editor = view.current!;
      const first = changes[0];
      editor.dispatch({
        changes,
        ...(selectEnd
          ? {
              selection: { anchor: first.from + first.insert.length },
              scrollIntoView: true,
              userEvent: 'input.paste',
            }
          : { annotations: Transaction.addToHistory.of(false) }),
      });
      if (selectEnd) editor.focus();
    },
  });
  const latest = useRef({ ...props, maxLength, uploads });
  latest.current = { ...props, maxLength, uploads };

  useLayoutEffect(() => {
    const editor = new EditorView({
      parent: host.current!,
      doc: value,
      extensions: [
        settings.of(editorOptions(disabled, isDark, hint, label)),
        EditorView.lineWrapping,
        EditorState.allowMultipleSelections.of(true),
        history(),
        markdown({ base: markdownLanguage }),
        syntaxHighlighting(markdownStyle),
        editorCompletions(() => ({
          ...latest.current,
          chooseImage: latest.current.uploads.choose,
        })),
        keymap.of([
          {
            key: 'Mod-Enter',
            run: () => {
              const current = latest.current;
              if (
                !current.disabled &&
                !current.uploads.pending &&
                !editor.composing
              )
                current.onSubmitShortcut?.();
              return true;
            },
          },
          { key: 'Mod-h', run: openSearchPanel },
          ...(['bold', 'italic', 'link'] as const).map((action, i) => ({
            key: 'Mod-' + ['b', 'i', 'k'][i],
            run: (target: EditorView) => {
              if (!target.state.readOnly) runEditorAction(target, action);
              return true;
            },
          })),
          ...searchKeymap,
          ...defaultKeymap,
          ...historyKeymap,
        ]),
        EditorState.transactionFilter.of((tr) => {
          if (
            tr.docChanged &&
            !tr.annotation(external) &&
            tr.newDoc.length > latest.current.maxLength &&
            tr.newDoc.length > tr.startState.doc.length
          ) {
            setLimit(true);
            return [];
          }
          return tr;
        }),
        EditorView.updateListener.of((update) => {
          if (
            update.docChanged &&
            !update.transactions.some((tr) => tr.annotation(external))
          ) {
            setLimit(false);
            latest.current.onChange(update.state.doc.toString());
          }
        }),
      ],
    });
    view.current = editor;
    return () => {
      view.current = null;
      editor.destroy();
    };
  }, []);
  useLayoutEffect(() => {
    view.current!.dispatch({
      effects: settings.reconfigure(
        editorOptions(disabled, isDark, hint, label),
      ),
    });
  }, [disabled, isDark, hint, label]);
  useLayoutEffect(() => {
    const editor = view.current!;
    if (editor.state.doc.toString() !== value) {
      editor.dispatch({
        changes: { from: 0, to: editor.state.doc.length, insert: value },
        annotations: [external.of(true), Transaction.addToHistory.of(false)],
      });
    }
  }, [value]);
  useLayoutEffect(() => {
    if (typeof ResizeObserver === 'undefined') return;
    const observer = new ResizeObserver(([entry]) =>
      setNarrow(entry.contentRect.width < 640),
    );
    observer.observe(root.current!);
    return () => observer.disconnect();
  }, []);
  useLayoutEffect(() => {
    const editor = view.current!;
    editor.requestMeasure();
    return active === 'split'
      ? linkPanes(editor.scrollDOM, preview.current!)
      : undefined;
  }, [active, full]);

  const showPreview =
    active !== 'edit' ||
    (compact &&
      !full &&
      (uploads.pending > 0 || value.includes('/vision-artifacts/')));
  const rendered = React.useDeferredValue(value);
  const expand = () => {
    if (props.onExpandFullscreen) return props.onExpandFullscreen();
    setFull(!full);
    if (compact && mode !== 'preview') setMode(full ? 'edit' : 'split');
  };
  return (
    <div
      ref={root}
      className="pudding-md-editor"
      data-compact={compact && !full}
      data-mode={active}
      data-full={full}
      style={
        {
          '--pm-bg': token.colorBgContainer,
          '--pm-fg': token.colorText,
          '--pm-line': token.colorBorder,
          '--pm-accent': 'var(--pudding-chat-accent, ' + token.colorLink + ')',
          '--pm-hover': token.colorPrimaryBg,
          '--pm-dim': token.colorTextSecondary,
          '--pm-success': token.colorSuccess,
          '--pm-mono': token.fontFamilyCode,
        } as React.CSSProperties
      }
      onKeyDown={(event) => {
        if (full && event.key === 'Escape' && !event.defaultPrevented) {
          event.stopPropagation();
          setFull(false);
          if (compact && mode === 'split') setMode('edit');
        }
      }}
      onPasteCapture={(event) => {
        if (!event.clipboardData.files?.length || active === 'preview') return;
        event.preventDefault();
        event.stopPropagation();
        uploads.receive(event.clipboardData.files);
      }}
      onDragOverCapture={(event) => {
        if (!event.dataTransfer.types.includes('Files')) return;
        event.preventDefault();
        if (disabled || active === 'preview') return;
        setDrag(
          Array.from(event.dataTransfer.items ?? []).some((item) =>
            item.type.startsWith('image/'),
          )
            ? '松开以插入正文图片'
            : props.onFileAttachment
              ? '松开以添加任务附件'
              : '请拖入图片文件',
        );
      }}
      onDragLeave={(event) => {
        if (
          !(event.relatedTarget instanceof Node) ||
          !event.currentTarget.contains(event.relatedTarget)
        )
          setDrag('');
      }}
      onDropCapture={(event) => {
        setDrag('');
        if (!event.dataTransfer.files.length) return;
        event.preventDefault();
        event.stopPropagation();
        if (disabled || active === 'preview') return;
        const position = view.current?.posAtCoords({
          x: event.clientX,
          y: event.clientY,
        });
        uploads.receive(event.dataTransfer.files, position ?? undefined);
      }}
    >
      <ImagePicker uploads={uploads} />
      <EditorToolbar
        mode={active}
        setMode={setMode}
        disabled={disabled}
        full={full}
        narrow={narrow}
        choose={uploads.choose}
        run={(action) => runEditorAction(view.current!, action)}
        expand={expand}
      />
      <div className="pm-panes">
        <div ref={host} className="pm-source" hidden={active === 'preview'} />
        {showPreview && (
          <div
            className="pm-preview"
            ref={preview}
            role="region"
            aria-label={label + '预览'}
          >
            <ImageUploads.Provider value={uploads}>
              {rendered.trim() ? (
                <RichMarkdown workspaceId={workspaceId} content={rendered} />
              ) : (
                <button type="button" onClick={() => setMode('edit')}>
                  还没有内容，返回编辑
                </button>
              )}
            </ImageUploads.Provider>
          </div>
        )}
      </div>
      <div className="pm-status">
        <UploadStatus uploads={uploads} />
        {limit && (
          <button type="button" onClick={() => view.current?.focus()}>
            字数达到上限，请精简后再输入
          </button>
        )}
        <span>
          {value.length} / {maxLength}
        </span>
      </div>
      {drag && (
        <div role="status" className="pm-drop">
          {drag}
        </div>
      )}
    </div>
  );
}
