import React, { useEffect, useRef, useState } from 'react';
import { Alert, Button, Input, Select, Spin, Tag } from 'antd';
import {
  ArrowUpOutlined,
  PaperClipOutlined,
  DownloadOutlined,
  UserOutlined,
  FileDoneOutlined,
  CloseOutlined,
} from '@ant-design/icons';
import type { TextAreaRef } from 'antd/es/input/TextArea';
import { getAgentName } from '../utils/chatStateUtils';
import { ProfileAvatar } from '../components/ProfileAvatar';
import { Body } from './NodeConversation';
import type { Studio } from './StudioContext';
import type { TaskDto } from '../../workspace-tasks/types';
import {
  mergePosts,
  type Post,
  type DiscussionApi,
  type PostDraft,
} from './discussionApi';

export function usePosts(api: DiscussionApi) {
  const [posts, setPosts] = useState<Post[]>([]);
  const [before, setBefore] = useState<number>();
  const [busy, setBusy] = useState(true);
  const [error, setError] = useState(false);
  const [rev, refresh] = React.useReducer((n) => n + 1, 0);
  const [paging, setPaging] = useState(false);
  useEffect(() => {
    let live = true;
    let timer: number | undefined;
    async function read() {
      try {
        if (document.hidden && timer !== undefined) return;
        const data = await api.read();
        if (!live) return;
        setPosts((old) => mergePosts(old, data.items));
        setBefore((old) => old ?? data.before ?? 0);
        setError(false);
      } catch {
        if (live) setError(true);
      } finally {
        if (live) {
          setBusy(false);
          timer = window.setTimeout(read, 15000);
        }
      }
    }
    void read();
    return () => {
      live = false;
      window.clearTimeout(timer);
    };
  }, [api, rev]);
  const older = async () => {
    if (paging || !before) return;
    setPaging(true);
    try {
      const data = await api.read(before);
      setPosts((old) => mergePosts(old, data.items));
      setBefore(data.before || 0);
      setError(false);
    } catch {
      setError(true);
    } finally {
      setPaging(false);
    }
  };
  return {
    posts,
    busy,
    error,
    refresh,
    append: (post: Post) => setPosts((old) => mergePosts(old, [post])),
    more: before ? (
      <Button type="link" loading={paging} onClick={older}>
        加载更早的讨论
      </Button>
    ) : null,
  };
}

function Attachment({ api, post }: { api: DiscussionApi; post: Post }) {
  const [failed, fail] = useState(false);
  const [loading, setLoading] = useState(false);
  const [preview, show] = useState('');
  useEffect(
    () => () => {
      if (preview) URL.revokeObjectURL(preview);
    },
    [preview],
  );
  const image = /\.(png|jpe?g|webp|gif)$/i.test(post.fileName || '');
  const fetchFile = async (view: boolean) => {
    setLoading(true);
    fail(false);
    try {
      const file = await api.file(post);
      if (!(file instanceof Blob) || file.size !== post.fileSize)
        throw new Error();
      if (view) {
        show(URL.createObjectURL(file));
        return;
      }
      const url = URL.createObjectURL(file);
      const link = document.createElement('a');
      link.href = url;
      link.download = post.fileName!;
      link.click();
      window.setTimeout(() => URL.revokeObjectURL(url), 1000);
    } catch {
      fail(true);
    } finally {
      setLoading(false);
    }
  };
  return (
    <div className="ps-attached">
      <Button
        loading={loading}
        icon={<PaperClipOutlined />}
        onClick={() => void fetchFile(image)}
      >
        {post.fileName} · {Math.ceil(post.fileSize / 1024)} KB
      </Button>
      {image && (
        <Button
          type="text"
          aria-label="下载附件"
          icon={<DownloadOutlined />}
          onClick={() => void fetchFile(false)}
        />
      )}
      {preview && (
        <button
          type="button"
          className="ps-image"
          onClick={() => show('')}
          title="收起图片"
        >
          <img
            src={preview}
            alt={post.fileName}
            onError={() => {
              show('');
              fail(true);
            }}
          />
        </button>
      )}
      {failed && (
        <Button type="link" onClick={() => void fetchFile(false)}>
          附件暂时无法打开，重试下载
        </Button>
      )}
    </div>
  );
}

export function TaskDiscussion({
  studio,
  task,
  api,
  thread,
  filesOnly,
  showDiscussion,
}: {
  studio: Studio;
  task: TaskDto;
  api: DiscussionApi;
  thread: ReturnType<typeof usePosts>;
  filesOnly: boolean;
  showDiscussion: () => void;
}) {
  const id = task.taskId;
  const draft = studio.postDrafts[id] || {};
  const input = useRef<TextAreaRef>(null);
  const picker = useRef<HTMLInputElement>(null);
  const [pick, select] = useState(false);
  const [problem, report] = useState('');
  const [missed, setMissed] = useState<Post>();
  const [retrying, retry] = useState(false);
  const change = (next: PostDraft) => {
    studio.setPostDrafts((old) => {
      const updated = { ...old, [id]: { ...old[id], ...next } };
      if (!Object.values(updated[id]).some(Boolean)) delete updated[id];
      return updated;
    });
  };
  const addFile = (file?: File) => {
    if (!file) return;
    if (
      file.size < 1 ||
      file.size > 8 * 1024 * 1024 ||
      file.name.length > 180
    ) {
      report('请选择名称不超过 180 字且大小在 1 字节至 8 MB 之间的文件。');
      return;
    }
    report('');
    change({ file });
  };
  const invite = async (post: Post) => {
    retry(true);
    try {
      await api.invite(post);
      setMissed(undefined);
    } catch {
      setMissed(post);
    } finally {
      retry(false);
    }
  };
  const send = async () => {
    if (draft.sending) return;
    if (!draft.content?.trim() && !draft.file) {
      report('写下想讨论的内容，或选择一个附件。');
      input.current?.focus();
      return;
    }
    change({ sending: true });
    report('');
    try {
      const post = await api.publish(draft);
      thread.append(post);
      studio.setPostDrafts((old) => {
        const next = { ...old };
        delete next[id];
        return next;
      });
      if (post.mention) await invite(post);
      window.requestAnimationFrame(() =>
        input.current?.resizableTextArea?.textArea.scrollIntoView?.({
          block: 'nearest',
        }),
      );
    } catch {
      change({ sending: false });
      report('未确认发表结果，请刷新核对后重试。草稿已保留。');
    }
  };
  const agent = (key?: string) => studio.agents.find((a) => a.agentId === key);
  const name = (key?: string) => {
    const a = agent(key);
    return a ? getAgentName(a) : key || '智能体';
  };
  const participants = studio.agents.filter(
    (a) => a.isEnabled && !a.isFrozen && a.mainSessionId,
  );
  const shown = thread.posts.filter(
    (post) => !filesOnly || post.deliverable || post.fileName,
  );
  return (
    <div className="ps-conversation">
      {thread.error && (
        <Alert
          type="warning"
          message="暂时无法读取讨论。"
          action={<Button onClick={thread.refresh}>重试</Button>}
        />
      )}
      {thread.busy && <Spin />}
      {thread.more}
      {!thread.busy && !thread.error && !shown.length && (
        <div className="ps-quiet">
          {filesOnly
            ? '当前记录中还没有交付物或附件。'
            : '还没有人留言。可以先补充背景，或邀请智能体一起讨论。'}
          <Button
            type="link"
            onClick={() => {
              showDiscussion();
              window.requestAnimationFrame(() => input.current?.focus());
            }}
          >
            {filesOnly ? '前往讨论提交' : '写第一条留言'}
          </Button>
        </div>
      )}
      {shown.map((post) => {
        const bot = post.authorKind === 'agent' && agent(post.authorId);
        const quoted = thread.posts.find((p) => p.commentId === post.replyTo);
        return (
          <article className="ps-post" key={post.commentId}>
            {bot ? (
              <ProfileAvatar agent={bot} size={32} />
            ) : (
              <span className="ps-face">
                <UserOutlined />
              </span>
            )}
            <div>
              <div className="ps-meta">
                <strong>
                  {post.authorKind === 'agent'
                    ? name(post.authorId)
                    : post.authorKind === 'system'
                      ? '系统'
                      : post.authorId || '用户'}
                </strong>
                <time>
                  {new Date(post.createdAtUtc).toLocaleString('zh-CN')}
                </time>
                {post.deliverable && <Tag color="green">交付物</Tag>}
                {post.mention && <span>@{name(post.mention)}</span>}
                {!filesOnly && (
                  <Button
                    type="text"
                    size="small"
                    disabled={draft.sending}
                    onClick={() => {
                      change({ reply: post });
                      input.current?.focus();
                    }}
                  >
                    回复
                  </Button>
                )}
              </div>
              {post.replyTo && (
                <blockquote>
                  {quoted
                    ? (quoted.content || quoted.fileName)?.slice(0, 240)
                    : '引用了更早的留言'}
                </blockquote>
              )}
              {post.content && (
                <Body text={post.content} workspaceId={studio.workspaceId} />
              )}
              {post.fileName && <Attachment api={api} post={post} />}
            </div>
          </article>
        );
      })}
      {missed && (
        <Alert
          type="warning"
          message="留言已保存，邀请尚未确认。"
          action={
            <Button loading={retrying} onClick={() => invite(missed)}>
              重试邀请
            </Button>
          }
        />
      )}
      {!filesOnly && (
        <div className="ps-write">
          {problem && (
            <Alert
              type="warning"
              message={problem}
              action={
                <Button
                  onClick={() => {
                    thread.refresh();
                    report('');
                    input.current?.focus();
                  }}
                >
                  刷新讨论
                </Button>
              }
            />
          )}
          {draft.reply && (
            <div className="ps-quote">
              <span>回复 · {draft.reply.content || draft.reply.fileName}</span>
              <Button
                size="small"
                type="text"
                aria-label="取消引用"
                icon={<CloseOutlined />}
                onClick={() => change({ reply: undefined })}
              />
            </div>
          )}
          {draft.file && (
            <Tag closable onClose={() => change({ file: undefined })}>
              {draft.file.name}
            </Tag>
          )}
          {draft.mention && (
            <Tag
              color="blue"
              closable
              onClose={() => change({ mention: undefined })}
            >
              邀请 @{name(draft.mention)} 回答
            </Tag>
          )}
          <Input.TextArea
            ref={input}
            variant="borderless"
            autoSize={{ minRows: 2, maxRows: 9 }}
            maxLength={32000}
            value={draft.content || ''}
            placeholder={
              draft.deliverable
                ? '说明交付内容和验证结果…'
                : '参与讨论，输入 @ 邀请智能体…'
            }
            disabled={draft.sending}
            onChange={(e) => {
              change({ content: e.target.value });
              if (/(^|\s)@$/.test(e.target.value)) select(true);
            }}
            onKeyDown={(e) => {
              if (
                e.key === 'Enter' &&
                (e.ctrlKey || e.metaKey) &&
                !e.nativeEvent.isComposing
              ) {
                e.preventDefault();
                void send();
              }
            }}
            onPaste={(e) => {
              if (e.clipboardData.files.length) {
                e.preventDefault();
                addFile(e.clipboardData.files[0]);
              }
            }}
          />
          <div className="ps-row">
            <input
              ref={picker}
              type="file"
              hidden
              onChange={(e) => {
                addFile(e.target.files?.[0]);
                e.target.value = '';
              }}
            />
            <Button
              disabled={draft.sending}
              type="text"
              aria-label="添加附件"
              title="附件或图片，最多 8 MB"
              icon={<PaperClipOutlined />}
              onClick={() => picker.current?.click()}
            />
            {pick ? (
              <Select
                open
                autoFocus
                showSearch
                optionFilterProp="label"
                aria-label="邀请智能体"
                placeholder="选择智能体"
                style={{ width: 160 }}
                onBlur={() => select(false)}
                onOpenChange={(open) => {
                  if (!open) select(false);
                }}
                notFoundContent={
                  <Button type="link" onClick={() => select(false)}>
                    暂无匹配，返回讨论
                  </Button>
                }
                onChange={(mention) => {
                  change({
                    mention,
                    content: draft.content?.replace(/@$/, ''),
                  });
                  select(false);
                  input.current?.focus();
                }}
                options={participants.map((a) => ({
                  value: a.agentId,
                  label: getAgentName(a),
                }))}
              />
            ) : (
              <Button
                type="text"
                disabled={draft.sending}
                onClick={() => select(true)}
              >
                @ 邀请
              </Button>
            )}
            <Button
              type={draft.deliverable ? 'default' : 'text'}
              aria-pressed={!!draft.deliverable}
              disabled={draft.sending}
              icon={<FileDoneOutlined />}
              onClick={() => change({ deliverable: !draft.deliverable })}
            >
              {draft.deliverable ? '取消交付' : '标为交付物'}
            </Button>
            <span className="ps-stretch" />
            <Button
              className="ps-primary"
              icon={<ArrowUpOutlined />}
              loading={draft.sending}
              onClick={send}
              title="Ctrl + Enter"
            >
              {draft.deliverable ? '提交交付物' : '发表'}
            </Button>
          </div>
        </div>
      )}
    </div>
  );
}
