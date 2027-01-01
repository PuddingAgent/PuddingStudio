import React, { useRef, useState } from 'react';
import { Alert, Button, Spin, Tag } from 'antd';
import {
  ArrowUpOutlined,
  PaperClipOutlined,
  FileDoneOutlined,
  CloseOutlined,
} from '@ant-design/icons';
import { formatTaskDisplayKey } from '@/components/tasks/taskNumber';
import { TASK_STATUS_LABELS } from '@/services/platform/taskStatus';
import { getAgentName } from '../utils/chatStateUtils';
import { TaskAuthor } from '@/components/tasks/TaskAuthor';
import { PuddingMarkdownEditor } from '@/components/markdown/PuddingMarkdownEditor';
import { keepMention } from './taskMarkdown';
import { Body } from './NodeConversation';
import { Attachment, usePosts } from '@/components/tasks/TaskThread';
import { importantUpdate } from '../viewport/messageProjection';
import type { Studio } from './useStudioState';
import type { TaskDto } from '@/contracts/tasks';
import {
  type Post,
  type DiscussionApi,
  type PostDraft,
} from './discussionApi';

export { Attachment, usePosts };

export function TaskDiscussion({
  studio,
  task,
  api,
  thread,
  onPublished,
}: {
  studio: Studio;
  task: TaskDto;
  api: DiscussionApi;
  thread: ReturnType<typeof usePosts>;
  onPublished: () => void;
}) {
  const id = task.taskId;
  const [pending, setPending] = useState(0);
  const [published, resetEditor] = React.useReducer(n => n + 1, 0);
  const draft = studio.postDrafts[id] || {};
  const composer = useRef<HTMLDivElement>(null);
  const focus = () => composer.current?.querySelector<HTMLElement>('[role="textbox"]')?.focus();
  const picker = useRef<HTMLInputElement>(null);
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
    if (studio.readOnly || pending || draft.sending) return;
    if (!draft.content?.trim() && !draft.file) {
      report('写下想讨论的内容，或选择一个附件。');
      focus();
      return;
    }
    change({ sending: true });
    report('');
    try {
      const post = await api.publish(draft);
      thread.append(post);
      resetEditor();
      onPublished();
      studio.setPostDrafts((old) => {
        const next = { ...old };
        delete next[id];
        return next;
      });
      if (post.mention) await invite(post);
      window.requestAnimationFrame(() =>
        composer.current?.scrollIntoView?.({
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
  const shown = thread.posts;
  const background = new Set(shown.filter(post => post.authorKind !== 'user' && !post.fileName &&
    !post.deliverable && !post.mention && !importantUpdate(post.content)));
  const renderPost = (post: Post) => {
    const quoted = thread.posts.find((p) => p.commentId === post.replyTo);
    return (
      <article className="ps-post" key={post.commentId}>
        <div>
          <div className="ps-meta">
            <TaskAuthor post={post} workspaceId={studio.workspaceId} agents={studio.agents}
              agentStatuses={studio.agentStatuses} workingAgentIds={studio.workingAgentIds} />
            <time>
              {new Date(post.createdAtUtc).toLocaleString('zh-CN')}
            </time>
            {post.deliverable && <Tag color="green">交付物</Tag>}
            {post.mention &&
              !post.content?.includes('@' + name(post.mention)) && (
                <span>@{name(post.mention)}</span>
              )}
              <Button
                type="text"
                size="small"
                disabled={draft.sending || studio.readOnly}
                onClick={() => {
                  change({ reply: post });
                  focus();
                }}
              >
                回复
              </Button>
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
  };
  return (
    <div className="ps-conversation">
      <div className="ps-meta">普通留言不会自动派单或审批。提及智能体可邀请对方参与讨论。</div>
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
          还没有人留言。可以先补充背景，或邀请智能体一起讨论。
          {!studio.readOnly && <Button
            type="link"
            onClick={() => {
              window.requestAnimationFrame(() => focus());
            }}
          >
            写第一条留言
          </Button>}
        </div>
      )}
      {shown.filter(post => !background.has(post)).map(renderPost)}
      {!!background.size && (
        <details>
          <summary>后台协作 · {background.size} 条</summary>
          {[...background].map(renderPost)}
        </details>
      )}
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
        {!studio.readOnly && <div className="ps-write" ref={composer}>
          {problem && (
            <Alert
              type="warning"
              message={problem}
              action={
                <Button
                  onClick={() => {
                    thread.refresh();
                    report('');
                    focus();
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
                disabled={draft.sending}
                aria-label="取消引用"
                icon={<CloseOutlined />}
                onClick={() => change({ reply: undefined })}
              />
            </div>
          )}
          {draft.file && (
            <Tag
              closable={!draft.sending}
              onClose={() => change({ file: undefined })}
            >
              {draft.file.name}
            </Tag>
          )}
          <PuddingMarkdownEditor key={id + published} workspaceId={studio.workspaceId}
            variant="compact" label="讨论正文" value={draft.content ?? ''}
            placeholder={draft.deliverable ? '说明交付内容和验证结果…' : '参与讨论，输入 @ 邀请智能体…'}
            disabled={draft.sending} onPendingUploadsChange={setPending}
            mentions={studio.agents.filter(a => a.isEnabled && !a.isFrozen && a.mainSessionId)
              .map(a => ({ id: a.agentId, name: getAgentName(a), avatar: a.avatarEmoji,
                model: a.cliModelId || a.preferredModelId }))}
            taskRefs={studio.tasks.map(item => ({
              number: formatTaskDisplayKey(item), title: item.title, status: TASK_STATUS_LABELS[item.status],
            })).filter(ref => ref.number)}
            onMention={({ id, name }, start) => change({ mention: { id, name, start } })}
            onChange={content => change({ content, mention: keepMention(draft.content ?? '', content, draft.mention) })}
            onSubmitShortcut={send} onFileAttachment={addFile}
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
              title="添加文件附件，最多 8 MB"
              icon={<PaperClipOutlined />}
              onClick={() => picker.current?.click()}
            />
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
            {draft.mention && (
              <Button
                size="small"
                type="text"
                disabled={draft.sending}
                className="ps-md-recipient"
                title="取消邀请，保留正文"
                onClick={() => change({ mention: undefined })}
              >
                邀请 @{draft.mention.name} 回答 <CloseOutlined />
              </Button>
            )}
            <Button
              className="ps-primary"
              icon={<ArrowUpOutlined />}
              disabled={!!pending}
              loading={draft.sending}
              onClick={send}
              title="Ctrl + Enter"
            >
              {draft.deliverable ? '提交交付物' : '发表'}
            </Button>
          </div>
        </div>}
    </div>
  );
}
