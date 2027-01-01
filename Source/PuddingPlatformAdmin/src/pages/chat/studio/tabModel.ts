import type { GitDiffPageRequest } from '@/components/git/gitApi';
import type { Target as GitHubItemPageRequest } from '@/components/github/githubApi';
export type { GitHubItemPageRequest };
export type { GitDiffPageRequest };
import type { InboxRequest } from './useTaskInbox';
import type { TaskDto } from '@/contracts/tasks';
import type { SideOpenRequest } from '../documents/SideOpener';

import type { TaskEditorSeed, TaskEditorState } from '@/components/tasks/TaskEditorWorkspace';
import type { Account } from '@/components/github/githubApi';

export type TaskEditorPage = TaskEditorSeed & {
  kind: 'task-editor';
  draftId: string;
  workspaceId: string;
  github?: { target: GitHubItemPageRequest; user: Account };
} & (
  | { mode: 'edit'; task: TaskDto; taskId: string }
  | { mode: 'create'; task?: never }
);

export type Page =
  | TaskEditorPage
  | ({ kind: 'github-item' } & GitHubItemPageRequest)
  | ({ kind: 'git-diff' } & GitDiffPageRequest)
  | { kind: 'chat'; agentId?: string; session?: string; title?: string }
  | { kind: 'tasks' | 'workflows' }
  // 双击或「在标签页打开」后由并排副栏升格的资源页；锚点变化复用同一标签。
  | ({ kind: 'resource' } & SideOpenRequest)
  | {
      kind: 'detail';
      section?: import('./taskSections').Section;
      task?: TaskDto;
      inboxTarget?: InboxRequest & { version: number; workspace: string };
      runId?: string;
      nodeId?: string;
      title?: string;
      taskId?: string;
    };

export function pageKey(page: Page): string {
  if (page.kind === 'task-editor')
    return page.mode === 'edit' ? 'task-editor:edit:' + page.taskId : 'task-editor:new:' + page.draftId;
  if (page.kind === 'chat')
    return page.session
      ? 'session:' + page.session
      : 'agent:' + (page.agentId || '');
  if (page.kind === 'github-item')
    return `github-item:${JSON.stringify([page.workspaceId, page.rootId, page.repository, page.type, page.number])}`;
  if (page.kind === 'git-diff')
    return (
      'git-diff:' +
      JSON.stringify([
        page.workspaceId,
        page.rootId,
        page.worktreeId,
        page.mode,
        page.baseCommit,
        page.headCommit,
        page.path,
        page.review?.taskId,
        page.review?.delivery.deliveryId,
        page.review?.previous?.deliveryId,
      ])
    );
  if (page.kind === 'resource')
    return (
      'resource:' +
      JSON.stringify([page.ref?.rootId, page.path, page.ref?.versionRef])
    );
  if (page.kind === 'detail') {
    const id = page.task?.taskId || page.taskId;
    return id ? 'task:' + id : 'run:' + page.runId;
  }
  return page.kind;
}

export interface Tab {
  key: string;
  page: Page;
  pinned?: boolean;
  editor?: TaskEditorState;
}
export interface Deck {
  items: Tab[];
  recent: string[];
  closed: Tab[];
}
export const emptyDeck: Deck = { items: [], recent: [], closed: [] };

type PreviewPage = Extract<Page, { kind: 'git-diff' | 'github-item' }>;
export function canPreview(page: Page): page is PreviewPage {
  return page.kind === 'git-diff' || page.kind === 'github-item';
}

export function visitDiff(deck: Deck, page: PreviewPage): Deck {
  const key = pageKey(page);
  const existing = deck.items.find((t) => t.key === key);
  if (existing && canPreview(existing.page)) {
    // A single click must never demote a permanent tab back to preview.
    return activate(deck, {
      ...page,
      preview: !!page.preview && !!existing.page.preview && !existing.pinned,
    });
  }
  const preview =
    page.preview &&
    deck.items.find(
      (t) => !t.pinned && t.page.kind === page.kind && t.page.preview,
    );
  if (!preview) return activate(deck, page);
  return {
    items: deck.items.map((t) => (t === preview ? { key, page } : t)),
    recent: [key, ...deck.recent.filter((k) => k !== preview.key && k !== key)],
    closed: deck.closed.filter((t) => t.key !== key),
  };
}

export function visit(deck: Deck, page: Page): Deck {
  return canPreview(page)
    ? visitDiff(deck, page)
    : activate(deck, page);
}

function activate(deck: Deck, page: Page): Deck {
  const key = pageKey(page);
  const existing = deck.items.find((t) => t.key === key);
  return {
    items: existing
      ? deck.items.map((t) => (t === existing && page.kind !== 'task-editor' ? { ...t, page } : t))
      : [...deck.items, { key, page }],
    recent: [key, ...deck.recent.filter((k) => k !== key)],
    closed: deck.closed.filter((t) => t.key !== key),
  };
}

// Closing changes presentation only. No workflow cancellation or session deletion.
export function closePages(deck: Deck, keys: string[]): Deck {
  const closing = deck.items.filter((t) => !t.pinned && keys.includes(t.key));
  if (!closing.length || closing.length === deck.items.length) return deck;
  return {
    items: deck.items.filter((t) => !closing.includes(t)),
    recent: deck.recent.filter((k) => !closing.some((t) => t.key === k)),
    closed: [...closing, ...deck.closed]
      .filter((t) => t.key !== 'agent:' && (t.page.kind !== 'task-editor' || t.editor?.dirty))
      .filter((t, index) => index < 10 || t.page.kind === 'task-editor'),
  };
}

export function pinPage(deck: Deck, key: string): Deck {
  const items = deck.items.map(
    (t): Tab =>
      t.key === key
        ? {
            ...t,
            pinned: !t.pinned,
            page:
              canPreview(t.page)
                ? { ...t.page, preview: false }
                : t.page,
          }
        : t,
  );
  items.sort((a, b) => Number(!!b.pinned) - Number(!!a.pinned));
  return { ...deck, items };
}

export function movePage(deck: Deck, key: string, target: string): Deck {
  const items = [...deck.items];
  const from = items.findIndex((t) => t.key === key);
  const to = items.findIndex((t) => t.key === target);
  if (
    from < 0 ||
    to < 0 ||
    from === to ||
    !!items[from].pinned !== !!items[to].pinned
  )
    return deck;
  items.splice(to, 0, ...items.splice(from, 1));
  return { ...deck, items };
}

export const TAB_MIN_WIDTH = 136;
export const TAB_MAX_WIDTH = 220;

export function estimateTabWidth(label: string, hasBadge = false): number {
  const contentWidth =
    66 +
    Array.from(label).reduce(
      (n, c) => n + (c.charCodeAt(0) > 255 ? 14 : 8),
      0,
    ) +
    (hasBadge ? 16 : 0);
  return Math.min(TAB_MAX_WIDTH, Math.max(TAB_MIN_WIDTH, contentWidth));
}

// Choose by priority, paint in user order. A hidden item cannot displace the active one.
export function visibleKeys(deck: Deck, widths: number[], available: number) {
  const result = new Set<string>();
  const rank = (tab: Tab) =>
    tab.key === deck.recent[0]
      ? 0
      : tab.pinned
        ? 1
        : 2 + deck.recent.indexOf(tab.key);
  const order = deck.items
    .map((tab, index) => ({ tab, index }))
    .sort((a, b) => rank(a.tab) - rank(b.tab));
  for (const { tab, index } of order) {
    const width = widths[index] + (result.size ? 2 : 0);
    if (!result.size || width <= available) {
      result.add(tab.key);
      available -= width;
    }
  }
  return result;
}
