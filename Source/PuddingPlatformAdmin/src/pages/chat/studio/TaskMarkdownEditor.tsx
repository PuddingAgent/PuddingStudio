import { ImageUploads } from '@/components/markdown/UploadFeedback';
import { useTaskPictures } from '@/components/tasks/taskPictures';
import React, { useId, useLayoutEffect, useRef, useState } from 'react';
import { Input } from 'antd';
import type { TextAreaRef } from 'antd/es/input/TextArea';
import {
  BoldOutlined,
  ItalicOutlined,
  StrikethroughOutlined,
  LinkOutlined,
  UnorderedListOutlined,
  OrderedListOutlined,
  CheckSquareOutlined,
  CodeOutlined,
  CommentOutlined,
  FontSizeOutlined,
} from '@ant-design/icons';
import type { Studio } from './useStudioState';
import { getAgentName } from '../utils/chatStateUtils';
import { ProfileAvatar } from '../components/ProfileAvatar';
import { Body } from './NodeConversation';
import {
  editMarkdown,
  keepMention,
  mentionQuery,
  type Format,
  type Mention,
} from './taskMarkdown';
import './taskMarkdown.less';

type Props = {
  studio: Studio;
  label: string;
  value?: string;
  placeholder?: string;
  disabled?: boolean;
  inputRef?: React.RefObject<TextAreaRef | null>;
  mention?: Mention;
  onChange: (value: string, mention?: Mention) => void;
  onSubmit?: () => void;
  pending?: (delta: number) => void;
  onFile?: (file: File) => void;
};
const tools: [Format, string, React.ReactNode][] = [
  ['mention', '提及智能体', '@'],
  ['heading', '标题', <FontSizeOutlined />],
  ['bold', '粗体 (Ctrl+B)', <BoldOutlined />],
  ['italic', '斜体 (Ctrl+I)', <ItalicOutlined />],
  ['strike', '删除线', <StrikethroughOutlined />],
  ['quote', '引用', <CommentOutlined />],
  ['code', '代码', <CodeOutlined />],
  ['link', '链接 (Ctrl+K)', <LinkOutlined />],
  ['list', '无序列表', <UnorderedListOutlined />],
  ['ordered', '有序列表', <OrderedListOutlined />],
  ['check', '任务清单', <CheckSquareOutlined />],
];
const shortcuts: Record<string, Format> = { b: 'bold', i: 'italic', k: 'link' };

export function TaskMarkdownEditor({
  studio,
  label,
  value = '',
  placeholder,
  disabled,
  inputRef,
  mention,
  onChange,
  onSubmit,
  onFile,
  pending,
}: Props) {
  const local = useRef<TextAreaRef>(null);
  const input = inputRef || local;
  const area = () => input.current?.resizableTextArea?.textArea;
  const [preview, setPreview] = useState(false);
  const [query, setQuery] = useState<ReturnType<typeof mentionQuery>>();
  const [active, setActive] = useState(0);
  const [limit, setLimit] = useState(false);
  const composing = useRef(false);
  const selection = useRef<{ start: number; end: number } | null>(null);
  const listId = useId();
  React.useEffect(() => {
    if (disabled && onSubmit) {
      setPreview(false);
      setQuery(undefined);
    }
  }, [disabled, onSubmit]);
  const agents = query
    ? studio.agents.filter(
        (a) =>
          a.isEnabled &&
          !a.isFrozen &&
          (!onSubmit || a.mainSessionId) &&
          (getAgentName(a) + ' ' + a.agentId)
            .toLowerCase()
            .includes(query.query),
      )
    : [];
  const current = Math.min(active, agents.length - 1);
  const option = (i: number) => listId + '-' + i;

  useLayoutEffect(() => {
    if (preview || !selection.current) return;
    const { start, end } = selection.current;
    selection.current = null;
    area()?.focus();
    area()?.setSelectionRange(start, end);
  });
  useLayoutEffect(() => {
    if (query && current >= 0)
      document
        .getElementById(option(current))
        ?.scrollIntoView?.({ block: 'nearest' });
  }, [query, current]);

  function suggest(text: string, caret: number) {
    setQuery(mentionQuery(text, caret));
    setActive(0);
  }
  function write(text: string, start: number, end: number, choice?: Mention) {
    if (disabled) return;
    if (text.length > 32000) {
      setLimit(true);
      return;
    }
    setLimit(false);
    selection.current = { start, end };
    onChange(text, choice || keepMention(value, text, mention));
    setQuery(undefined);
  }
  function format(action: Format) {
    const field = area();
    if (!field) return;
    const edited = editMarkdown(
      value,
      { start: field.selectionStart, end: field.selectionEnd },
      action,
    );
    write(edited.value, edited.start, edited.end);
    if (action === 'mention' && edited.value.length <= 32000)
      suggest(edited.value, edited.start);
  }
  function choose(i: number) {
    const agent = agents[i];
    if (!query || !agent) return;
    const name = getAgentName(agent);
    const token = '@' + name + ' ';
    const text = value.slice(0, query.start) + token + value.slice(query.end);
    const caret = query.start + token.length;
    write(
      text,
      caret,
      caret,
      onSubmit ? { id: agent.agentId, name, start: query.start } : undefined,
    );
  }
  const pictures = useTaskPictures({
    input, value, workspaceId: studio.workspaceId, pending, onFile, disabled,
    onInsert: (text, start, end, focus) => {
      if (focus && !preview) selection.current = { start, end };
      onChange(text, keepMention(value, text, mention));
      setQuery(undefined);
    },
  });
  const showWrite = () => {
    setPreview(false);
    window.requestAnimationFrame(() => input.current?.focus());
  };
  return (
    <div className="ps-markdown" data-discussion={!!onSubmit}>
      <div className="ps-md-bar">
        <button type="button" aria-pressed={!preview} onClick={showWrite}>
          编写
        </button>
        <button
          type="button"
          aria-pressed={preview}
          onClick={() => {
            setQuery(undefined);
            setPreview(true);
          }}
        >
          预览
        </button>
        {!preview && (
          <div className="ps-md-tools" role="group" aria-label="Markdown 格式">
            {pictures.button}
            {tools.map(([action, title, icon]) => (
              <button
                type="button"
                key={action}
                disabled={disabled}
                title={title}
                aria-label={title}
                onMouseDown={(e) => e.preventDefault()}
                onClick={() => format(action)}
              >
                {icon}
              </button>
            ))}
          </div>
        )}
      </div>
      {pictures.status}
      <div hidden={preview} className="ps-md-field">
        <Input.TextArea
          aria-label={label}
          placeholder={placeholder}
          ref={input}
          variant="borderless"
          autoSize={{ minRows: onSubmit ? 2 : 3, maxRows: 9 }}
          disabled={disabled}
          value={value}
          maxLength={32000}
          aria-autocomplete="list"
          aria-controls={query ? listId : undefined}
          aria-activedescendant={current >= 0 ? option(current) : undefined}
          onChange={(e) => {
            const field = e.target;
            setLimit(false);
            onChange(field.value, keepMention(value, field.value, mention));
            if (!composing.current) suggest(field.value, field.selectionStart);
          }}
          onCompositionStart={() => {
            composing.current = true;
            setQuery(undefined);
          }}
          onCompositionEnd={(e) => {
            composing.current = false;
            suggest(e.currentTarget.value, e.currentTarget.selectionStart);
          }}
          onBlur={() => setQuery(undefined)}
          onClick={() => setQuery(undefined)}
          onKeyDown={(e) => {
            if (
              e.nativeEvent.isComposing ||
              composing.current ||
              e.keyCode === 229
            )
              return;
            if (query) {
              if (e.key === 'Escape') {
                e.preventDefault();
                e.stopPropagation();
                setQuery(undefined);
                return;
              }
              if (
                agents.length &&
                ['ArrowDown', 'ArrowUp', 'Enter', 'Tab'].includes(e.key) &&
                !e.shiftKey
              ) {
                e.preventDefault();
                if (e.key === 'Enter' || e.key === 'Tab') choose(current);
                else
                  setActive(
                    (current +
                      (e.key === 'ArrowDown' ? 1 : -1) +
                      agents.length) %
                      agents.length,
                  );
                return;
              }
              if (['ArrowRight', 'ArrowLeft', 'End', 'Home'].includes(e.key))
                setQuery(undefined);
            }
            if (e.metaKey || e.ctrlKey) {
              const action = shortcuts[e.key.toLowerCase()];
              if (action) {
                e.preventDefault();
                format(action);
              }
              if (e.key === 'Enter' && onSubmit) {
                e.preventDefault();
                if (!pictures.uploads.pending) onSubmit();
              }
            }
          }}
          {...pictures.handlers}
        />
        {query && (
          <div className="ps-md-picker" onMouseDown={(e) => e.preventDefault()}>
            <div className="ps-md-note">
              {onSubmit
                ? mention
                  ? '重新选择将更换本条留言的受邀者'
                  : '选择一位智能体，发表后邀请回答'
                : '在正文中提及，不发送通知'}
            </div>
            <div role="listbox" id={listId} aria-label="选择智能体">
              {agents.map((agent, i) => (
                <button
                  type="button"
                  role="option"
                  id={option(i)}
                  key={agent.agentId}
                  tabIndex={-1}
                  aria-selected={i === current}
                  onClick={() => choose(i)}
                >
                  <ProfileAvatar agent={agent} size={24} />
                  <span>{getAgentName(agent)}</span>
                </button>
              ))}
            </div>
            {!agents.length && (
              <button type="button" onClick={() => setQuery(undefined)}>
                没有匹配的智能体，继续编写
              </button>
            )}
          </div>
        )}
      </div>
      {(preview || !!pictures.uploads.pending || value.includes('/vision-artifacts/')) && (
        <div className="ps-md-preview">
          {value.trim() ? (
            <ImageUploads.Provider value={pictures.uploads}>
              <Body text={value} workspaceId={studio.workspaceId} />
            </ImageUploads.Provider>
          ) : (
            <button type="button" onClick={showWrite}>
              还没有内容，返回编写
            </button>
          )}
        </div>
      )}
      {limit && (
        <button type="button" onClick={showWrite}>
          内容超过 32,000 字，请精简后重试
        </button>
      )}
    </div>
  );
}
