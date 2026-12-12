import type * as React from 'react';
import type { AdminMenuRouteConfig } from './menuIcons';

type Entry = {
  path: string;
  label: string;
  icon: React.ReactNode;
  group: string;
};
const groups: Record<string, string> = {
  home: '工作台',
  workspace: '工作台',
  globalAgentTemplate: '工作台',
  orchestration: '工作台',
  session: '会话与记忆',
  memoryLibrary: '会话与记忆',
  autoDream: '会话与记忆',
  llmResourcePool: '模型与能力',
  voiceModels: '模型与能力',
  toolManagement: '模型与能力',
  skillManagement: '模型与能力',
  homeAssistant: '模型与能力',
  storage: '运行与数据',
  indexStatus: '运行与数据',
  tokenStats: '运行与数据',
  runtimeManagement: '运行与数据',
  keyVault: '安全与权限',
};

export function navigation(
  routes: AdminMenuRouteConfig[],
  label: (key: string) => string,
  admin: boolean,
) {
  const sections = new Map<string, Entry[]>();
  function add(
    items: AdminMenuRouteConfig[],
    prefix = 'menu',
    parent?: AdminMenuRouteConfig,
  ) {
    for (const route of items) {
      if (
        route.hideInMenu ||
        !route.name ||
        !route.path ||
        (route.name === 'autoDream' && !admin)
      )
        continue;
      const key = prefix + '.' + route.name;
      if (route.routes?.length) {
        add(route.routes, key, route);
        continue;
      }
      const group = parent
        ? label(prefix)
        : groups[String(route.name)] ?? '其他';
      if (!sections.has(group)) sections.set(group, []);
      sections
        .get(group)!
        .push({
          path: route.path,
          label: label(key),
          group,
          icon: route.icon ?? parent?.icon,
        });
    }
  }
  add(routes);
  return Array.from(sections);
}
