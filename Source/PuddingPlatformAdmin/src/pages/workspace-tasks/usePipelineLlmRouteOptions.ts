import type { DefaultOptionType } from 'antd/es/select';
import { useEffect, useMemo, useState } from 'react';
import { listLlmModels, listLlmProviders } from '@/services/platform/api';

/** 显式声明继承当前工作区默认主代理模型的路由保留字（与后端 PipelineModelRoutes 一致）。 */
export const INHERIT_WORKSPACE_DEFAULT_ROUTE = 'inherit_workspace_default';

export function formatRouteDisplayLabel(routeKey?: string | null): string {
  if (!routeKey) return '未指定';
  if (routeKey === INHERIT_WORKSPACE_DEFAULT_ROUTE) {
    return '继承工作区主代理';
  }
  return routeKey;
}

export interface PipelineLlmRouteOptionGroup {
  providerId: string;
  providerName: string;
  models: Array<{
    routeKey: string;
    modelId: string;
    displayName: string;
  }>;
}

/**
 * 加载当前系统已启用的 LLM Provider 与非 Embedding 对话模型列表，
 * 供 Workflow 模板全局默认模型、节点级模型属性及启动时覆盖选择器共用。
 */
export function usePipelineLlmRouteOptions(active = true) {
  const [groups, setGroups] = useState<PipelineLlmRouteOptionGroup[]>([]);
  const [loading, setLoading] = useState(false);

  useEffect(() => {
    if (!active) return;
    let cancelled = false;
    setLoading(true);

    (async () => {
      try {
        const providers = await listLlmProviders();
        const enabledProviders = (providers ?? []).filter(
          (p) => p.isEnabled !== false,
        );
        const loaded = await Promise.all(
          enabledProviders.map(async (p) => {
            try {
              const models = await listLlmModels(p.providerId);
              const chatModels = (models ?? [])
                .filter((m) => !m.isDeprecated && !m.isEmbedding)
                .map((m) => ({
                  routeKey: `${p.providerId}/${m.modelId}`,
                  modelId: m.modelId,
                  displayName:
                    m.name && m.name !== m.modelId
                      ? `${p.providerId}/${m.modelId} (${m.name})`
                      : `${p.providerId}/${m.modelId}`,
                }));
              return {
                providerId: p.providerId,
                providerName: p.name || p.providerId,
                models: chatModels,
              };
            } catch {
              return {
                providerId: p.providerId,
                providerName: p.name || p.providerId,
                models: [],
              };
            }
          }),
        );
        if (!cancelled) {
          setGroups(loaded.filter((g) => g.models.length > 0));
        }
      } catch {
        if (!cancelled) {
          setGroups([]);
        }
      } finally {
        if (!cancelled) {
          setLoading(false);
        }
      }
    })();

    return () => {
      cancelled = true;
    };
  }, [active]);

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
