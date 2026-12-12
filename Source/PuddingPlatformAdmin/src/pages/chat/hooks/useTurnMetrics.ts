import { request } from '@umijs/max';
import { useEffect, useRef, useState } from 'react';

export interface TurnMetrics {
  turnId: string;
  providerId?: string | null;
  modelId?: string | null;
  modelName?: string | null;
  providerTtftMs?: number | null;
  totalDurationMs?: number | null;
  toolCount: number;
  modelCalls: number;
  pricedCalls: number;
  totalTokens?: number | null;
  promptTokens?: number | null;
  completionTokens?: number | null;
  price?: { currency?: string; total: number; input: number; cacheHit: number; output: number } | null;
}

// Only completed, rendered turns are eligible. Keep previous pages while scrolling,
// but never reuse the same turn ID across sessions or requery on every text delta.
export function useTurnMetrics(sessionId: string | null | undefined, visibleIds: string[]) {
  const [cache, setCache] = useState(() => ({
    sessionId, rows: new Map<string, TurnMetrics>(),
  }));
  const current = useRef(cache);
  const key = JSON.stringify([...new Set(visibleIds)].filter(id => id && id.length <= 64));
  useEffect(() => {
    if (current.current.sessionId !== sessionId) {
      current.current = { sessionId, rows: new Map() };
      setCache(current.current);
    }
    if (!sessionId) return;
    const ids = (JSON.parse(key) as string[]).filter(id => !current.current.rows.has(id));
    if (!ids.length) return;

    const controller = new AbortController();
    const load = async () => {
      for (let i = 0; i < ids.length; i += 40) {
        const batch = ids.slice(i, i + 40);
        const query = new URLSearchParams();
        for (const id of batch) query.append('turnIds', id);
        const rows = await request<TurnMetrics[]>(
          `/api/sessions/${encodeURIComponent(sessionId)}/turn-metrics?${query}`,
          { method: 'GET', signal: controller.signal, skipErrorHandler: true },
        );
        if (controller.signal.aborted || !Array.isArray(rows)) return;
        const next = new Map(current.current.rows);
        for (const row of rows) if (batch.includes(row.turnId)) next.set(row.turnId, row);
        current.current = { sessionId, rows: next };
        setCache(current.current);
      }
    };
    // Coalesce virtual-row measurements and scroll bursts. Unavailable metrics
    // must never interrupt reading or trigger global error notifications.
    const timer = window.setTimeout(() => { void load().catch(() => {}); }, 100);
    return () => {
      window.clearTimeout(timer);
      controller.abort();
    };
  }, [key, sessionId]);
  return cache.sessionId === sessionId ? cache.rows : undefined;
}
