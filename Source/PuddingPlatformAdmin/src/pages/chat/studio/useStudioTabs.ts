import { useEffect, useRef, useState } from 'react';
import {
  closePages,
  emptyDeck,
  pageKey,
  visit,
  type GitDiffPageRequest,
  type Page,
} from './tabModel';

export type TabNavigation = {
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
  const [deck, setDeck] = useState(() => visit(emptyDeck, chat));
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
  const closeTabs = (keys: string[]) => {
    const next = closePages(deck, keys);
    setDeck(next);
    if (next.recent[0] !== current.key)
      route(next.items.find((t) => t.key === next.recent[0])!.page);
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
    selectNode,
    newChat,
  };
}
