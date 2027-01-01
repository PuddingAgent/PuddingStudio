import { recentTaskDrafts } from '@/components/tasks/taskEditorDraft';
import type { TaskEditorState } from '@/components/tasks/TaskEditorWorkspace';
import type { TaskDto } from '@/contracts/tasks';
import { useCallback, useEffect, useRef, useState } from 'react';
import {
  closePages,
  emptyDeck,
  pageKey,
  visit,
  type GitDiffPageRequest,
  type Page,
} from './tabModel';

export type TabNavigation = {
  workspaceId?: string;
  readOnly?: boolean;
  agentId?: string;
  historyId?: string;
  title?: string;
  onAgentChange?: (id?: string) => void;
  onSelectSession?: (id: string) => void;
};

export function useStudioTabs(props: TabNavigation) {
  const chat: Page = {
    kind: 'chat',
    agentId: props.agentId,
    session: props.historyId,
    title: props.title,
  };
  const chatKey = pageKey(chat);
  const [closing, setClosing] = useState<string[]>([]);
  const [deck, setDeck] = useState(() => {
    const workspaceId = props.workspaceId;
    const initial = visit(emptyDeck, chat);
    if (!workspaceId || props.readOnly) return initial;
    initial.closed = recentTaskDrafts(workspaceId).map(({ draftId, title }) => {
      const page: Page = { kind: 'task-editor', workspaceId, mode: 'create', draftId };
      return { key: pageKey(page), page, editor: { title, dirty: true, saving: false } };
    });
    return initial;
  });
  const current = deck.items.find((t) => t.key === deck.recent[0])!;
  const previous = useRef(chatKey);
  useEffect(() => {
    if (previous.current === chatKey) return;
    previous.current = chatKey;
    setDeck((old) => {
      const next = visit(old, chat);
      return closePages(next, ['agent:']);
    });
  }, [chatKey]);
  useEffect(() => {
    if (!props.title) return;
    setDeck((old) => ({
      ...old,
      items: old.items.map((t) =>
        t.key === chatKey && t.page.kind === 'chat'
          ? { ...t, page: { ...t.page, title: props.title } }
          : t,
      ),
    }));
  }, [chatKey, props.title]);

  const route = (page: Page) => {
    if (page.kind !== 'chat' || pageKey(page) === chatKey) return;
    if (page.session) props.onSelectSession?.(page.session);
    else props.onAgentChange?.(page.agentId);
  };
  const activate = (page: Page) => {
    setDeck((old) => visit(old, page));
    route(page);
  };
  // All close gestures (including middle click and Close Others) pass through here.
  const requestClose = (from: typeof deck, keys: string[]) => {
    const targets = from.items.filter(t => !t.pinned && keys.includes(t.key));
    if (!targets.length || targets.length === from.items.length || targets.some(t => t.editor?.saving)) {
      setDeck(from);
      setClosing([]);
      return;
    }
    const dirty = targets.find(t => t.page.kind === 'task-editor' && t.editor?.dirty);
    if (dirty) {
      setDeck(from);
      setClosing([dirty.key, ...keys.filter(k => k !== dirty.key)]);
      return;
    }
    const next = closePages(from, keys);
    setDeck(next);
    setClosing([]);
    if (next.recent[0] !== current.key)
      route(next.items.find(t => t.key === next.recent[0])!.page);
  };
  const closeTabs = (keys: string[]) => requestClose(deck, keys);
  const editorChanged = useCallback((key: string, editor: TaskEditorState) => {
    setDeck(old => ({ ...old, items: old.items.map(t => t.key === key ? { ...t, editor } : t) }));
  }, []);
  const continueEditing = (page: Page) => {
    setClosing([]);
    activate(page);
  };
  const finishEditor = (key: string, keep: boolean, saved?: TaskDto) => {
    // On save navigate atomically, even if the editor is pinned or is the last tab.
    const finish = (old: typeof deck) => {
      const base = saved ? visit(old, { kind: 'detail', task: saved }) :
        old.items.length === 1 ? visit(old, chat) : old;
      return closePages({
        ...base,
        items: base.items.map(t => t.key === key
          ? { ...t, pinned: false, editor: keep ? t.editor : undefined } : t),
      }, [key]);
    };
    const rest = closing[0] === key ? closing.slice(1) : [];
    if (rest.length) requestClose(finish(deck), rest);
    else {
      setClosing([]);
      if (saved) setDeck(finish);
      else {
        const next = finish(deck);
        setDeck(next);
        route(next.items.find(t => t.key === next.recent[0])!.page);
      }
    }
  };
  const showAgent = (agentId: string) => {
    const page: Page = { kind: 'chat', agentId };
    if (pageKey(page) === chatKey) props.onAgentChange?.(agentId);
    activate(page);
  };
  const selectNode = (runId: string, nodeId?: string) => {
    setDeck((old) => ({
      ...old,
      items: old.items.map((t) =>
        t.key === current.key && t.page.kind === 'detail'
          ? {
              ...t,
              page: {
                ...t.page,
                section: '执行记录' as const,
                inboxTarget: undefined,
                runId,
                nodeId,
              },
            }
          : t,
      ),
    }));
  };
  const newChat = (agentId?: string) =>
    setDeck((old) => visit(old, { kind: 'chat', agentId }));
  return {
    deck,
    setDeck,
    current,
    chat,
    chatKey,
    activate,
    openGitDiff: (req: GitDiffPageRequest) =>
      activate({ ...req, kind: 'git-diff' }),
    pinCurrentGitDiff: () => {
      if (current.page.kind === 'git-diff' && current.page.preview)
        activate({ ...current.page, preview: false });
    },
    showAgent,
    closeTabs,
    closing: closing[0],
    editorChanged,
    continueEditing,
    finishEditor,
    selectNode,
    newChat,
  };
}
