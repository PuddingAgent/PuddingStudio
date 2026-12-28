import { useCallback, useEffect, useRef, useState } from 'react';
import {
  getAttentionPreferences,
  sendPresenceHeartbeat,
  updateAttentionPreferences,
} from '@/services/mobileApi';
import {
  type AttentionPreferences,
  attentionCenter,
} from '@/utils/attentionCenter';
import { watchTaskCompletions } from './workspaceAttention';

const CLIENT_DEVICE_ID_KEY = 'pudding_web_presence_device_id';
const HEARTBEAT_INTERVAL_MS = 30_000;

function getOrCreateWebClientId(): string {
  if (typeof window === 'undefined') return 'web-ssr';
  try {
    const existing = window.localStorage.getItem(CLIENT_DEVICE_ID_KEY);
    if (existing) return existing;
    const generated = `web_${Date.now().toString(36)}_${Math.random().toString(36).slice(2, 8)}`;
    window.localStorage.setItem(CLIENT_DEVICE_ID_KEY, generated);
    return generated;
  } catch {
    return 'web-ephemeral';
  }
}

export function useAttentionPreferences(context?: {
  workspaceId?: string;
  sessionId?: string | null;
  enabled?: boolean;
}) {
  const [preferences, setPreferences] = useState(() =>
    attentionCenter.getPreferences(),
  );
  const [saving, setSaving] = useState(false);
  const saveRevision = useRef(0);

  // 同步当前焦点上下文到 attentionCenter
  useEffect(() => {
    attentionCenter.setActiveContext({
      workspaceId: context?.workspaceId,
      sessionId: context?.sessionId,
    });
  }, [context?.workspaceId, context?.sessionId]);

  // 订阅其他组件对 attentionCenter 的更新
  useEffect(() => attentionCenter.subscribe(setPreferences), []);

  const notifyTasks =
    preferences.level === 'smart' || preferences.level === 'verbose';
  useEffect(() => {
    if (
      !context?.workspaceId ||
      context.enabled === false ||
      !notifyTasks ||
      process.env.NODE_ENV === 'test'
    )
      return;
    return watchTaskCompletions(context.workspaceId);
  }, [context?.workspaceId, context?.enabled, notifyTasks]);

  // 首次空闲拉取服务端偏好（避免在单测环境发起未 mock 的请求）
  useEffect(() => {
    if (process.env.NODE_ENV === 'test' || context?.enabled === false) return;
    let alive = true;
    const local = attentionCenter.getPreferences();
    void getAttentionPreferences(local)
      .then((remote) => {
        if (!alive || attentionCenter.getPreferences() !== local) return;
        attentionCenter.setPreferences(remote, true);
      })
      .catch(() => {
        // 离线或接口尚未就绪时保留本地偏好。
      });
    return () => {
      alive = false;
    };
  }, [context?.enabled]);

  // 焦点心跳上报（支持服务端焦点感知与升级阶梯）
  useEffect(() => {
    if (process.env.NODE_ENV === 'test' || context?.enabled === false) return;
    const deviceId = getOrCreateWebClientId();
    const isDesktopShell =
      typeof window !== 'undefined' &&
      Boolean(
        (window as unknown as { chrome?: { webview?: unknown } }).chrome
          ?.webview,
      );

    const report = () => {
      if (typeof document === 'undefined') return;
      const focusState =
        document.visibilityState === 'visible' &&
        (typeof document.hasFocus === 'function' ? document.hasFocus() : true)
          ? 'focused'
          : document.visibilityState === 'visible'
            ? 'idle'
            : 'background';
      void sendPresenceHeartbeat({
        deviceId,
        clientKind: isDesktopShell ? 'desktop' : 'web',
        focusState,
        activeWorkspaceId: context?.workspaceId,
        activeSessionId: context?.sessionId ?? undefined,
      }).catch(() => {
        // 心跳失败静默忽略
      });
    };

    report();
    const timer = window.setInterval(report, HEARTBEAT_INTERVAL_MS);
    const onVisChange = () => report();
    document.addEventListener('visibilitychange', onVisChange);
    window.addEventListener('focus', onVisChange);
    window.addEventListener('blur', onVisChange);
    return () => {
      window.clearInterval(timer);
      document.removeEventListener('visibilitychange', onVisChange);
      window.removeEventListener('focus', onVisChange);
      window.removeEventListener('blur', onVisChange);
    };
  }, [context?.workspaceId, context?.sessionId, context?.enabled]);

  const updatePreferences = useCallback(
    async (patch: Partial<AttentionPreferences>) => {
      const current = attentionCenter.getPreferences();
      const merged: AttentionPreferences = {
        ...current,
        ...patch,
        quietHours: patch.quietHours
          ? {
              ...(current.quietHours ?? {
                enabled: false,
                start: '22:00',
                end: '08:30',
              }),
              ...patch.quietHours,
            }
          : current.quietHours,
        channels: patch.channels
          ? { ...(current.channels ?? {}), ...patch.channels }
          : current.channels,
      };
      attentionCenter.setPreferences(merged, true);
      // Only the volume and general preferences are shared across devices.
      const { sounds: _sounds, ...remote } = merged;
      if (Object.keys(patch).every((key) => key === 'sounds')) return;
      const revision = ++saveRevision.current;
      setSaving(true);
      try {
        const saved = await updateAttentionPreferences(remote);
        if (revision === saveRevision.current) {
          attentionCenter.setPreferences({ ...remote, ...saved }, true);
        }
      } catch {
        // 保留本地已生效配置，等待下次联机同步
      } finally {
        if (revision === saveRevision.current) setSaving(false);
      }
    },
    [],
  );

  return {
    preferences,
    saving,
    updatePreferences,
  };
}
