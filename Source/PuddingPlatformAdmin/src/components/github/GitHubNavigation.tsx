import type { Studio } from '@/pages/chat/studio/StudioContext';
import { taskTitleWithNumber } from '@/components/tasks/taskNumber';
import { getTask } from '@/services/platform/api';
import {
  createReference,
  byteLength,
} from '@/pages/chat/references/referenceDrafts';
import { redactSecrets } from '@/pages/chat/references/redaction';
import { message } from 'antd';
import React, { createContext, useContext, useEffect, useState } from 'react';
import {
  account,
  githubError,
  itemLink,
  itemName,
  type Scope,
  type Target,
  type Detail,
  type Account,
} from './githubApi';

export const GitHubContext = createContext<{
  studio: Studio;
  overlay: boolean;
} | null>(null);

export function useQuery<T>(
  key: string,
  load: (signal: AbortSignal) => Promise<T>,
) {
  const [attempt, retry] = useState(0);
  const [result, setResult] = useState<{
    key: string;
    data?: T;
    error?: string;
  }>();
  useEffect(() => {
    const controller = new AbortController();
    const { signal } = controller;
    load(signal)
      .then((data) => {
        if (!signal.aborted) setResult({ key, data });
      })
      .catch((error) => {
        if (!signal.aborted) setResult({ key, error: githubError(error) });
      });
    return () => controller.abort();
  }, [key, attempt]);
  return {
    ...(result?.key === key ? result : undefined),
    retry: () => {
      setResult(undefined);
      retry((n) => n + 1);
    },
  };
}

export function useAccount(scope: Scope) {
  return useQuery(JSON.stringify([scope.workspaceId, scope.rootId]), (signal) =>
    account(scope, signal),
  );
}
export function Notice({
  error: hint,
  retry,
}: {
  error?: string;
  retry: () => void;
}) {
  return hint ? (
    <div role="alert" className="gh-notice">
      {hint}{' '}
      <button type="button" onClick={retry}>
        重新检测
      </button>
    </div>
  ) : (
    <div role="status" aria-label="正在读取 GitHub" className="gh-loading">
      <i />
      <i />
      <i />
    </div>
  );
}

export function stateName(item: { state: string; isDraft?: boolean }) {
  switch (item.state.toLowerCase()) {
    case 'merged':
      return '已合并';
    case 'closed':
      return '已关闭';
    default:
      return item.isDraft ? '草稿' : '开放中';
  }
}
export function date(value?: string) {
  if (!value || !Number.isFinite(Date.parse(value))) return '';
  return new Date(value).toLocaleDateString('zh-CN');
}
export function reference(target: Target, item: Detail) {
  const { workspaceId, rootId, repository, type, number } = target;
  const label = `${itemName(type)} #${number}`;
  const checks = item.checksSummary;
  const text = redactSecrets(item.body || '').text;
  let size = 0,
    excerpt = '';
  for (const ch of text) {
    size += byteLength(ch);
    if (size > 2048) break;
    excerpt += ch;
  }
  const truncated = excerpt.length < text.length || item.bodyTruncated;
  const content = [
    `${repository} · ${label} ${item.title}（${stateName(item)}）`,
    itemLink(target),
    item.headRefName && `${item.baseRefName} ← ${item.headRefName}`,
    checks &&
      `检查通过 ${checks.passed}，失败 ${checks.failed}，等待 ${checks.pending}`,
    excerpt,
    truncated && '…完整内容请查看 GitHub 原文。',
  ]
    .filter(Boolean)
    .join('\n');
  const draft = createReference({
    ref: {
      workspaceId,
      rootId,
      repoId: repository,
      resourceType: type === 'issues' ? 'issue' : 'pull_request',
      stableId: `#${number}`,
      versionRef: item.headCommit || item.updatedAt || item.createdAt,
    },
    content,
    language: 'markdown',
    truncated,
  });
  const title = redactSecrets(item.title).text;
  return {
    draft: { ...draft, label: `${label} · ${title}` },
    prefill: {
      title: `[${label}] ${title}`.slice(0, 160),
      description: draft.content || itemLink(target),
      acceptanceCriteria: `核对 ${label} 的要求，说明处理结果并附验证记录。`,
    },
  };
}

export function useGitHub(wide = false) {
  const host = useContext(GitHubContext);
  const studio = host?.studio;
  const reveal = () => {
    if (wide || host?.overlay) studio?.setFilesOpen(false);
    studio?.closeSide();
  };
  return {
    studio,
    revision: studio?.githubRevision ?? 0,
    open: (target: Target) => {
      if (!studio || target.workspaceId !== studio.workspaceId) return;
      reveal();
      studio.openGitHubItem(target);
    },
    task: (id: string) => {
      if (!studio) return;
      reveal();
      studio.tabs.activate({ kind: 'detail', taskId: id, section: '任务概述' });
    },
    applyItem: (
      target: Target,
      item: Detail,
      user: Account,
      action: 'quote' | 'task',
    ) => {
      if (
        !studio ||
        studio.readOnly ||
        target.workspaceId !== studio.workspaceId
      )
        return;
      const { draft, prefill } = reference(target, item);
      reveal();
      if (action === 'task') {
        if (user.write) studio.newTask('task', prefill, { target, user });
        return;
      }
      const added = studio.references.add(studio.referenceScope, draft);
      studio.tabs.activate(studio.tabs.chat);
      message.info(
        added ? '已添加到对话草稿，尚未发送' : '这条引用已在对话草稿中',
      );
    },
  };
}
// Only resolve uncached titles in details, never fan out across a page of GitHub results.
function TaskTitle({
  id,
  workspaceId,
  fallback,
}: {
  id: string;
  workspaceId: string;
  fallback: string;
}) {
  const { data } = useQuery(JSON.stringify([workspaceId, id]), () =>
    getTask(workspaceId, id),
  );
  return data?.workspaceId === workspaceId && data.taskId === id
    ? taskTitleWithNumber(data)
    : fallback;
}

export function TaskBadge({
  id,
  onOpen,
  ordinal,
  compact,
}: {
  id: string;
  onOpen: () => void;
  ordinal: number;
  compact?: boolean;
}) {
  const host = useContext(GitHubContext);
  const workspaceId = host?.studio.workspaceId;
  const task = host?.studio.tasks.find(
    (t) => t.workspaceId === workspaceId && t.taskId === id,
  );
  const label = `关联任务 ${ordinal}`;
  return (
    <button
      type="button"
      className="gh-badge"
      onClick={onOpen}
      title={task?.title || '打开任务'}
    >
      {task ? (
        taskTitleWithNumber(task)
      ) : compact || !workspaceId ? (
        label
      ) : (
        <TaskTitle id={id} workspaceId={workspaceId} fallback={label} />
      )}
    </button>
  );
}
