import '@ant-design/v5-patch-for-react-19';
import type { Settings as LayoutSettings } from '@ant-design/pro-components';
import type { RequestConfig } from '@umijs/max';
import { history } from '@umijs/max';
import { StyleProvider } from 'antd-style';
import React from 'react';
import { getInitialSettings, ThemeProviderContainer } from '@/components/ThemeMode';
import { currentUser as queryCurrentUser } from '@/services/ant-design-pro/api';
import { clearRecentWorkspaceVisit } from '@/utils/workspaceNavigation';
import FrontendVersionBadge from './components/FrontendVersionBadge';
import { GlobalSearchProvider } from './components/GlobalSearch';
import { useVisualViewport } from './hooks/useVisualViewport';
import { errorConfig } from './requestErrorConfig';
import { confirmConflicts } from '@/components/tasks/ConflictSummary';
import { registerTaskConflictConfirmation } from '@/services/platform/taskResourcesApi';
import './global.style';

const loginPath = '/user/login';
const bootstrapPath = '/bootstrap';

// 搜索读取当前账号的工作区记录，须挂在 Umi 的数据模型提供者内。
export const innerProvider = (container: React.ReactNode) => (
  <GlobalSearchProvider>{container}</GlobalSearchProvider>
);

function ViewportObserver() {
  useVisualViewport();
  return null;
}

export const rootContainer = (container: React.ReactNode) => {
  registerTaskConflictConfirmation(confirmConflicts);
  // Use a distinct cache key: the default antd-style cache inserts a style tag
  // per rule, making Ant Design scan thousands of tags on each page switch.
  return (
    <StyleProvider prefix="pudding" speedy>
      <ThemeProviderContainer>
        <ViewportObserver />
        {container}
        {/* 全局前端版本徽标（AGENTS.md「版本号约定」）：窄屏隐藏 */}
        <FrontendVersionBadge />
      </ThemeProviderContainer>
    </StyleProvider>
  );
};

/**
 * @see https://umijs.org/docs/api/runtime-config#getinitialstate
 * */
export async function getInitialState(): Promise<{
  settings?: Partial<LayoutSettings>;
  currentUser?: API.CurrentUser;
  loading?: boolean;
  fetchUserInfo?: () => Promise<API.CurrentUser | undefined>;
}> {
  const fetchUserInfo = async () => {
    try {
      const msg = await queryCurrentUser({
        skipErrorHandler: true,
      });
      return msg.data;
    } catch (_error) {
      history.push(loginTarget);
    }
    return undefined;
  };

  // 扫码打开安装包时，登录成功后回到同一工作区和下载目标。
  const { location } = history;
  const pathname = location.pathname.replace(/^\/admin(?=\/)/, '');
  const loginTarget = /^\/workspace\/[^/]+\/(feedback|artifacts)\/?$/.test(pathname)
    ? `${loginPath}?redirect=${encodeURIComponent(pathname + location.search)}`
    : loginPath;

  const checkBootstrapAndRedirect = async () => {
    try {
      const res = await fetch('/api/bootstrap/status');
      if (res.status === 403) {
        history.push(loginTarget);
        return;
      }
      const data = await res.json();
      if (data.needsSetup) {
        history.push(bootstrapPath);
      } else {
        history.push(loginTarget);
      }
    } catch {
      history.push(loginTarget);
    }
  };

  // Bootstrap / Login pages: skip auth check entirely
  if ([loginPath, bootstrapPath].includes(pathname)) {
    return {
      fetchUserInfo,
      settings: getInitialSettings(),
    };
  }

  const token = localStorage.getItem('pudding_token');

  if (!token) {
    // No token → check bootstrap status to decide where to redirect
    await checkBootstrapAndRedirect();
    return {
      fetchUserInfo,
      settings: getInitialSettings(),
    };
  }

  // Has token → try to validate it
  try {
    const msg = await queryCurrentUser({ skipErrorHandler: true });
    return {
      fetchUserInfo,
      currentUser: msg.data,
      settings: getInitialSettings(),
    };
  } catch {
    // Token expired/invalid → clear it and re-check bootstrap status
    localStorage.removeItem('pudding_token');
    clearRecentWorkspaceVisit();
    await checkBootstrapAndRedirect();
    return {
      fetchUserInfo,
      settings: getInitialSettings(),
    };
  }
}

/**
 * @name request 配置，可以配置错误处理
 * 它基于 axios 和 ahooks 的 useRequest 提供了一套统一的网络请求和错误处理方案。
 * @doc https://umijs.org/docs/max/request#配置
 */
export const request: RequestConfig = {
  // dev 环境通过 UmiJS proxy 转发到 PuddingPlatform 后端；mock 模式下由 mock/ 拦截
  baseURL: '/',
  ...errorConfig,
};
