import { history, useModel } from '@umijs/max';
import { DownOutlined, SearchOutlined } from '@ant-design/icons';
import { Dropdown } from 'antd';
import { createPortal } from 'react-dom';
import type { SearchPin } from '@/pages/chat/documents/SideOpener';
import './launcher.less';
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
  onPin?: (pin: SearchPin) => void;
  openTask?: (task: TaskDto) => void;
  quote?: (text: string) => void;
  navigate?: (path: string) => void;
};
export type SearchStart = 'all' | 'history' | 'quick' | 'commands';
type Launcher = {
  open: (initial?: SearchStart) => void;
  chat?: React.MutableRefObject<SearchScope | undefined>;
  setHost?: (host?: HTMLElement) => void;
};
const LauncherContext = createContext<Launcher>({ open: () => {} });
export const useGlobalSearch = () => useContext(LauncherContext).open;

export function useSearchScope(scope: SearchScope) {
  const { chat, open, setHost } = useContext(LauncherContext);
  const inChat = !!scope.onPin || !!scope.quote;
  // 仅把启动按钮挂到顶栏。并排预览由 Studio 管理。
  useLayoutEffect(() => {
    if (!setHost || !inChat) return;
    const toolbar = document.querySelector<HTMLElement>(
      '.ps-studio .ps-head > .ps-stretch',
    );
    if (toolbar) setHost(toolbar);
    return () => setHost(undefined);
  }, [setHost, inChat, scope.workspaceId]);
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

const SearchPanel =
  process.env.NODE_ENV === 'test'
    ? require('./SearchPanel').default
    : React.lazy(() => import('./SearchPanel'));

export function GlobalSearchProvider({ children }: React.PropsWithChildren) {
  const { initialState } = useModel('@@initialState');
  const currentUserId = getCurrentUserCacheKey(initialState?.currentUser);
  const chat = useRef<SearchScope | undefined>(undefined);
  const [host, setToolbar] = useState<HTMLElement>();
  const [panel, setPanel] = useState<{
    scope: SearchScope;
    initial: SearchStart;
    generation: number;
  }>();
  const open = useCallback(
    (initial: SearchStart = 'all') => {
      // Never substitute a previously visited workspace for a mounted Chat
      // that is still loading its workspace or has just lost access.
      const scope = chat.current ?? pageScope(currentUserId);
      setPanel((previous) => ({
        scope,
        initial,
        generation: (previous?.generation ?? 0) + 1,
      }));
    },
    [currentUserId],
  );
  const close = useCallback(() => setPanel(undefined), []);
  const setHost = useCallback(
    (next?: HTMLElement) => {
      setToolbar(next);
      if (!next) close();
    },
    [close],
  );
  const launcher = useMemo(() => ({ open, chat, setHost }), [open, setHost]);
  useEffect(() => {
    function onKeyDown(event: KeyboardEvent) {
      if (
        event.defaultPrevented ||
        event.isComposing ||
        event.keyCode === 229 ||
        event.altKey ||
        event.ctrlKey === event.metaKey
      )
        return;
      const key = event.key.toLowerCase();
      const quick = key === 'p' || event.code === 'KeyP';
      if (!quick && (key !== 'k' || event.shiftKey)) return;
      if (
        /^\/(?:admin\/)?(?:user|bootstrap)(?:\/|$)/.test(
          history.location.pathname,
        )
      )
        return;
      event.preventDefault();
      event.stopPropagation();
      if (event.repeat) return;
      const input = document.querySelector<HTMLInputElement>(
        '#pudding-global-query',
      );
      if (quick) open(event.shiftKey ? 'commands' : 'quick');
      else if (input) {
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
      {host &&
        createPortal(
          <div className="pf-launch" role="toolbar" aria-label="工作区搜索">
            <button
              type="button"
              title="快速查找 (Ctrl+P)"
              aria-label="快速查找"
              aria-keyshortcuts="Control+P"
              onClick={() => open('quick')}
            >
              <SearchOutlined />
              <span>快速查找</span>
              <kbd>Ctrl P</kbd>
            </button>
            <Dropdown
              trigger={['click']}
              menu={{
                items: [
                  {
                    key: 'quick',
                    label: '快速查找　Ctrl+P',
                    onClick: () => open('quick'),
                  },
                  {
                    key: 'commands',
                    label: '命令面板　Ctrl+Shift+P',
                    onClick: () => open('commands'),
                  },
                ],
              }}
            >
              <button
                type="button"
                aria-label="搜索与命令菜单"
                title="搜索与命令菜单"
              >
                <DownOutlined />
              </button>
            </Dropdown>
          </div>,
          host,
        )}
      {panel && (
        <React.Suspense fallback={null}>
          <SearchPanel
            key={panel.generation}
            scope={panel.scope}
            initial={panel.initial}
            onClose={close}
          />
        </React.Suspense>
      )}
    </LauncherContext.Provider>
  );
}
