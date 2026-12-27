import { history, useModel } from '@umijs/max';
import { DownOutlined, SearchOutlined } from '@ant-design/icons';
import { Dropdown } from 'antd';
import { createPortal } from 'react-dom';
import type { Hit } from './searchModel';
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
  openTask?: (task: TaskDto) => void;
  quote?: (text: string) => void;
  navigate?: (path: string) => void;
};
export type SearchStart = 'all' | 'history' | 'quick' | 'commands';
type StudioHost = { toolbar: HTMLElement; pane: HTMLElement };
type Launcher = {
  open: (initial?: SearchStart) => void;
  chat?: React.MutableRefObject<SearchScope | undefined>;
  setHost?: (host?: StudioHost) => void;
};
const LauncherContext = createContext<Launcher>({ open: () => {} });
export const useGlobalSearch = () => useContext(LauncherContext).open;

export function useSearchScope(scope: SearchScope) {
  const { chat, open, setHost } = useContext(LauncherContext);
  const inChat = !!scope.quote;
  // Studio owns the header and the flex container. Attach only while the
  // matching ChatMain is mounted, without changing the tab bar's width budget.
  useLayoutEffect(() => {
    if (!setHost || !inChat) return;
    const toolbar = document.querySelector<HTMLElement>(
      '.ps-studio .ps-head > .ps-stretch',
    );
    const pane = toolbar?.closest<HTMLElement>('.ps-pane');
    if (toolbar && pane) setHost({ toolbar, pane });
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

function useSafeCurrentUserId(): string | undefined {
  try {
    if (typeof useModel === 'function') {
      const model = useModel('@@initialState') as
        | {
            initialState?: { currentUser?: { userid?: string; name?: string } };
          }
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

const SearchSide =
  process.env.NODE_ENV === 'test'
    ? require('./SearchSide').default
    : React.lazy(() => import('./SearchSide'));

export function GlobalSearchProvider({ children }: React.PropsWithChildren) {
  const currentUserId = useSafeCurrentUserId();
  const chat = useRef<SearchScope | undefined>(undefined);
  const [host, setStudioHost] = useState<StudioHost>();
  const [side, setSide] = useState<{
    hit: Hit;
    term: string;
    scope: SearchScope;
  }>();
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
  const reset = useCallback(() => {
    close();
    setSide(undefined);
  }, [close]);
  const setHost = useCallback(
    (next?: StudioHost) => {
      setStudioHost(next);
      if (!next) reset();
    },
    [reset],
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
    const unlisten = history.listen(reset);
    return () => {
      window.removeEventListener('keydown', onKeyDown, true);
      unlisten();
    };
  }, [reset, open]);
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
          host.toolbar,
        )}
      {side && (
        <React.Suspense fallback={null}>
          <SearchSide
            {...side}
            pane={host?.pane}
            onClose={() => setSide(undefined)}
          />
        </React.Suspense>
      )}
      {panel && (
        <React.Suspense fallback={null}>
          <SearchPanel
            key={panel.generation}
            scope={panel.scope}
            initial={panel.initial}
            onClose={close}
            onPin={(hit: Hit, term: string) => {
              setSide({ hit, term, scope: panel.scope });
              close();
            }}
          />
        </React.Suspense>
      )}
    </LauncherContext.Provider>
  );
}
