import { history, useModel } from '@umijs/max';
import * as React from 'react';
import {
  createContext,
  useCallback,
  useContext,
  useEffect,
  useLayoutEffect,
  useMemo,
  useRef,
  useState,
} from 'react';
import type { WorkspaceAgentDto } from '@/services/platform/api';
import type { TaskDto } from '@/pages/workspace-tasks/types';
import {
  getCurrentUserCacheKey,
  parseWorkspaceRouteContext,
  readRecentWorkspaceVisit,
} from '@/utils/workspaceNavigation';

export type SearchScope = {
  workspaceId: string;
  agentId?: string;
  agents?: WorkspaceAgentDto[];
  tasks?: TaskDto[];
  openTask?: (task: TaskDto) => void;
  quote?: (text: string) => void;
  navigate?: (path: string) => void;
};
export type SearchStart = 'all' | 'history';
type Launcher = {
  open: (initial?: SearchStart) => void;
  chat?: React.MutableRefObject<SearchScope | undefined>;
};
const LauncherContext = createContext<Launcher>({ open: () => {} });
export const useGlobalSearch = () => useContext(LauncherContext).open;

export function useSearchScope(scope: SearchScope) {
  const { chat, open } = useContext(LauncherContext);
  useLayoutEffect(() => {
    if (!chat) return;
    chat.current = scope;
    return () => {
      if (chat.current === scope) chat.current = undefined;
    };
  }, [chat, scope]);
  return open;
}

function pageScope(currentUserId?: string): SearchScope {
  const { pathname, search } = history.location;
  const route = parseWorkspaceRouteContext(search);
  const workspace = pathname.match(/^\/workspace\/([^/]+)/)?.[1];
  const recent = readRecentWorkspaceVisit(currentUserId);
  const workspaceId =
    route.workspaceId ||
    (workspace && decodeURIComponent(workspace)) ||
    new URLSearchParams(search).get('workspace') ||
    recent?.workspaceId ||
    '';
  return {
    workspaceId,
    agentId:
      route.agentId ||
      (recent?.workspaceId === workspaceId ? recent.agentId : undefined),
  };
}

function useSafeCurrentUserId(): string | undefined {
  try {
    if (typeof useModel === 'function') {
      const model = useModel('@@initialState') as
        | { initialState?: { currentUser?: { userid?: string; name?: string } } }
        | undefined;
      return getCurrentUserCacheKey(model?.initialState?.currentUser);
    }
  } catch {
    // 兼容未挂载 @@initialState 的测试环境
  }
  return undefined;
}

const SearchPanel =
  process.env.NODE_ENV === 'test'
    ? require('./SearchPanel').default
    : React.lazy(() => import('./SearchPanel'));

export function GlobalSearchProvider({ children }: React.PropsWithChildren) {
  const currentUserId = useSafeCurrentUserId();
  const chat = useRef<SearchScope | undefined>(undefined);
  const [panel, setPanel] = useState<{
    scope: SearchScope;
    initial: SearchStart;
  }>();
  const open = useCallback((initial: SearchStart = 'all') => {
    const scope = chat.current?.workspaceId
      ? chat.current
      : pageScope(currentUserId);
    setPanel({ scope, initial });
  }, [currentUserId]);
  const launcher = useMemo(() => ({ open, chat }), [open]);
  const close = useCallback(() => setPanel(undefined), []);
  useEffect(() => {
    function onKeyDown(event: KeyboardEvent) {
      if (
        event.isComposing ||
        event.altKey ||
        event.shiftKey ||
        !(event.ctrlKey || event.metaKey) ||
        event.key.toLowerCase() !== 'k'
      )
        return;
      if (/^\/(?:user|bootstrap)(?:\/|$)/.test(history.location.pathname))
        return;
      event.preventDefault();
      event.stopPropagation();
      if (event.repeat) return;
      const input = document.querySelector<HTMLInputElement>(
        '#pudding-global-query',
      );
      if (input) {
        input.focus();
        input.select();
      } else open();
    }
    window.addEventListener('keydown', onKeyDown, true);
    const unlisten = history.listen(close);
    return () => {
      window.removeEventListener('keydown', onKeyDown, true);
      unlisten();
    };
  }, [close, open]);
  return (
    <LauncherContext.Provider value={launcher}>
      {children}
      {panel && (
        <React.Suspense fallback={null}>
          <SearchPanel {...panel} onClose={close} />
        </React.Suspense>
      )}
    </LauncherContext.Provider>
  );
}
