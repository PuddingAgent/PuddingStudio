import React from 'react';
import routes, { adminRoutes, standaloneRoutes } from '../../config/routes';
import { resolveAdminMenuRoutes } from '../layouts/AdminLayout/menuIcons';
import zhCNMenu from '../locales/zh-CN/menu';

function findRoute(path: string, list: any[] = routes): any | undefined {
  for (const route of list) {
    const child = route.routes ? findRoute(path, route.routes) : undefined;
    if (child) return child;
    if (route.path === path) return route;
  }
  return undefined;
}

function findTopLevelRoute(path: string): any | undefined {
  return adminRoutes.find((route: any) => route.path === path);
}

function visibleTopLevelPaths(): string[] {
  return adminRoutes
    .filter((route: any) => !route.hideInMenu)
    .map((route: any) => route.path);
}

describe('admin workspace menu routing', () => {
  it('resolves every configured admin icon name to a React element', () => {
    const resolvedRoutes = resolveAdminMenuRoutes(adminRoutes);
    const flattenedRoutes = resolvedRoutes.flatMap((route) => [route, ...(route.routes ?? [])]);

    for (const route of flattenedRoutes) {
      if (!route.icon) continue;
      expect(typeof route.icon).not.toBe('string');
      expect(React.isValidElement(route.icon)).toBe(true);
    }
  });

  it('loads standalone experiences outside the admin layout route', () => {
    expect(findRoute('/workspace-agent-template')?.redirect).toBe('/welcome');
    expect(findRoute('/workspace-tasks')).toMatchObject({
      component: './workflows',
      layout: false,
      hideInMenu: true,
    });
    expect(standaloneRoutes.map((route) => route.path)).toEqual(expect.arrayContaining([
      '/user',
      '/welcome',
      '/chat',
      '/pudding/workspaces',
    ]));
    expect(adminRoutes.map((route) => route.path)).not.toContain('/chat');
    expect(routes).toEqual(expect.arrayContaining([
      expect.objectContaining({
        path: '/',
        component: '@/layouts/AdminLayout',
        routes: adminRoutes,
      }),
    ]));
  });

  it('mounts workspace management inside AdminLayout and redirects legacy /pudding/workspaces', () => {
    expect(findRoute('/')).toEqual(expect.objectContaining({
      path: '/',
      name: 'home',
      icon: 'home',
      component: './home',
    }));

    const workspaceRoute = findTopLevelRoute('/workspace');
    expect(workspaceRoute).toEqual(expect.objectContaining({
      path: '/workspace',
      name: 'workspace',
      icon: 'appstore',
      component: './workspace',
    }));
    expect(workspaceRoute?.redirect).toBeUndefined();

    const legacyWorkspacesRoute = findRoute('/pudding/workspaces');
    expect(legacyWorkspacesRoute).toEqual(expect.objectContaining({
      path: '/pudding/workspaces',
      layout: false,
      hideInMenu: true,
      redirect: '/workspace',
    }));
    expect(legacyWorkspacesRoute?.component).toBeUndefined();

    expect(findRoute('/pudding/workspaces/:workspaceId')).toBeUndefined();
    expect(findRoute('/pudding/workspaces/:workspaceId/:agentId')).toBeUndefined();
    expect(findRoute('/workspace-studio')).toBeUndefined();

    expect(findRoute('/workspace/:id/settings')).toEqual(expect.objectContaining({
      path: '/workspace/:id/settings',
      component: './workspace-settings-redirect',
      hideInMenu: true,
    }));

    expect(findRoute('/workspace/:id')).toEqual(expect.objectContaining({
      path: '/workspace/:id',
      component: './workspace/[id]',
      hideInMenu: true,
    }));
  });

  it('uses the management label expected by the admin sidebar', () => {
    expect(zhCNMenu['menu.workspace']).toBe('工作区管理');
    expect(zhCNMenu['menu.home']).toBe('首页');
  });

  it('exposes the read-only Agent orchestration viewer', () => {
    expect(findTopLevelRoute('/orchestration')).toEqual(expect.objectContaining({
      path: '/orchestration',
      name: 'orchestration',
      icon: 'branches',
      component: './orchestration',
    }));
    expect(zhCNMenu['menu.orchestration']).toBe('智能体任务图');
  });

  it('groups system-level account and permission pages under system config', () => {
    const systemConfigRoute = findTopLevelRoute('/system-config');

    expect(systemConfigRoute).toEqual(expect.objectContaining({
      path: '/system-config',
      name: 'systemConfig',
      icon: 'setting',
    }));

    expect(systemConfigRoute?.routes).toEqual(expect.arrayContaining([
      expect.objectContaining({ path: '/system-config/user-management', name: 'userManagement' }),
      expect.objectContaining({ path: '/system-config/team-management', name: 'teamManagement' }),
      expect.objectContaining({ path: '/system-config/role-management', name: 'roleManagement' }),
    ]));

    expect(findTopLevelRoute('/user-management')).toBeUndefined();
    expect(findTopLevelRoute('/team-management')).toBeUndefined();
    expect(findTopLevelRoute('/role-management')).toBeUndefined();
    expect(zhCNMenu['menu.systemConfig']).toBe('系统配置');
    expect(zhCNMenu['menu.systemConfig.userManagement']).toBe('用户管理');
    expect(zhCNMenu['menu.systemConfig.teamManagement']).toBe('团队管理');
    expect(zhCNMenu['menu.systemConfig.roleManagement']).toBe('权限角色');
  });

  it('groups approval governance pages under security approval', () => {
    const approvalRoute = findTopLevelRoute('/tool-approval');

    expect(approvalRoute).toEqual(expect.objectContaining({
      path: '/tool-approval',
      name: 'toolApproval',
      icon: 'safety',
    }));

    expect(approvalRoute?.routes).toEqual(expect.arrayContaining([
      expect.objectContaining({ path: '/tool-approval/allowlist', name: 'allowlist' }),
      expect.objectContaining({ path: '/tool-approval/audit', name: 'audit' }),
    ]));

    expect(zhCNMenu['menu.toolApproval']).toBe('安全审批');
    expect(zhCNMenu['menu.toolApproval.allowlist']).toBe('审批白名单');
    expect(zhCNMenu['menu.toolApproval.audit']).toBe('审批审计');
  });

  it('renders the diagnostics overview without redirecting to itself', () => {
    const overview = findRoute('/diagnostics/overview');
    expect(overview.component).toBe('./diagnostics/DiagnosticsPage');
    expect(overview.redirect).toBeUndefined();
  });

  it('keeps system config as the last visible top-level menu item', () => {
    const paths = visibleTopLevelPaths();

    expect(paths.at(-1)).toBe('/system-config');
  });
});
