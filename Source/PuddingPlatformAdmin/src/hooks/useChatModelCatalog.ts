import { useEffect, useState } from 'react';
import { listLlmModels, listLlmProviders } from '@/services/platform/api';

export interface ChatModelGroup {
  providerId: string;
  providerName: string;
  models: Array<{
    routeKey: string;
    modelId: string;
    name?: string;
    displayName: string;
  }>;
}

export function useChatModelCatalog(active = true) {
  const [groups, setGroups] = useState<ChatModelGroup[]>([]);
  const [loading, setLoading] = useState(false);
  const [revision, setRevision] = useState(0);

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
                  name: m.name?.trim(),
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
  }, [active, revision]);

  return { groups, loading, reload: () => setRevision(n => n + 1) };
}
