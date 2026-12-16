import type { DefaultOptionType } from 'antd/es/select';
import { useMemo } from 'react';
import { useChatModelCatalog } from '@/hooks/useChatModelCatalog';

/** 显式声明继承当前工作区默认主代理模型的路由保留字（与后端 PipelineModelRoutes 一致）。 */
export const INHERIT_WORKSPACE_DEFAULT_ROUTE = 'inherit_workspace_default';

export function formatRouteDisplayLabel(routeKey?: string | null): string {
  if (!routeKey) return '未指定';
  if (routeKey === INHERIT_WORKSPACE_DEFAULT_ROUTE) {
    return '继承工作区主代理';
  }
  return routeKey;
}

export type { ChatModelGroup as PipelineLlmRouteOptionGroup } from '@/hooks/useChatModelCatalog';

export function usePipelineLlmRouteOptions(active = true) {
  const { groups, loading } = useChatModelCatalog(active);

  const selectOptions = useMemo<DefaultOptionType[]>(() => {
    const opts: DefaultOptionType[] = [
      {
        label: '快捷策略',
        options: [
          {
            value: INHERIT_WORKSPACE_DEFAULT_ROUTE,
            label: '继承工作区默认主代理模型 (inherit_workspace_default)',
          },
        ],
      },
    ];
    for (const g of groups) {
      opts.push({
        label: `${g.providerName} (${g.providerId})`,
        options: g.models.map((m) => ({
          value: m.routeKey,
          label: m.displayName,
        })),
      });
    }
    return opts;
  }, [groups]);

  return { groups, selectOptions, loading };
}
