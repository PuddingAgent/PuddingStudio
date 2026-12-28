import {
  type AttentionLevel,
  type AttentionPreferencesDto,
  DEFAULT_ATTENTION_PREFERENCES,
} from '@/services/mobileApi';

import {
  DEFAULT_SOUNDS,
  playNotificationSound,
  type SceneSound,
  type SoundScene,
} from './notificationSound';

export type AttentionPriority = 'p0' | 'p1' | 'p2';

export interface AttentionPreferences extends AttentionPreferencesDto {
  sounds: Record<SoundScene, SceneSound>;
}

export interface AttentionEventInput {
  eventKey: string;
  priority: AttentionPriority;
  /** Only explicit task completions can pass the smart level's P2 filter. */
  completion?: 'task' | 'reply';
  workspaceId?: string;
  sessionId?: string;
  title: string;
  body: string;
  pendingCount?: number;
  onClick?: () => void;
}

export interface AttentionNotifyResult {
  notified: boolean;
  soundPlayed: boolean;
  desktopShown: boolean;
  reason?:
    | 'muted'
    | 'level_filtered'
    | 'quiet_hours'
    | 'muted_until'
    | 'baseline_known'
    | 'duplicate_key'
    | 'focused_same_session'
    | 'cooldown'
    | 'other_tab_handled';
}

const PREFS_STORAGE_KEY = 'pudding_attention_prefs_v1';
const BROADCAST_CHANNEL_NAME = 'pudding-attention-dedup-v1';
const LOCAL_DEDUP_KEY = 'pudding_attention_dedup_last_v1';
export const ATTENTION_COOLDOWN_MS = 15_000;

export const ATTENTION_LEVEL_META: Record<
  AttentionLevel,
  { label: string; shortLabel: string; description: string }
> = {
  muted: {
    label: '静音',
    shortLabel: '静音',
    description: '只显示页内红点和待办数量。',
  },
  attention_only: {
    label: '仅需要我时提醒',
    shortLabel: '仅待办',
    description: '有审批、提问或阶段确认时提醒。',
  },
  smart: {
    label: '智能提醒（默认）',
    shortLabel: '智能',
    description: '需要我、任务受阻或任务完成时提醒。',
  },
  verbose: {
    label: '详细提醒',
    shortLabel: '详细',
    description: '在智能提醒的基础上，增加回复完成提醒。',
  },
};

function normalizePreferences(
  prefs: Partial<AttentionPreferences>,
  sounds = DEFAULT_SOUNDS,
): AttentionPreferences {
  const defaults = DEFAULT_ATTENTION_PREFERENCES;
  const resolve = (scene: SoundScene) => {
    const sound = prefs.sounds?.[scene];
    return {
      enabled:
        typeof sound?.enabled === 'boolean'
          ? sound.enabled
          : sounds[scene].enabled,
      preset:
        sound?.preset === 'wood' || sound?.preset === 'bell'
          ? sound.preset
          : sounds[scene].preset,
    };
  };
  return {
    ...defaults,
    ...prefs,
    level:
      prefs.level && Object.hasOwn(ATTENTION_LEVEL_META, prefs.level)
        ? prefs.level
        : defaults.level,
    soundVolume:
      typeof prefs.soundVolume === 'number' &&
      Number.isFinite(prefs.soundVolume)
        ? Math.min(1, Math.max(0, prefs.soundVolume))
        : defaults.soundVolume,
    quietHours: { ...defaults.quietHours, ...prefs.quietHours },
    channels: { ...defaults.channels, ...prefs.channels },
    sounds: {
      completion: resolve('completion'),
      attention: resolve('attention'),
    },
  };
}

export function loadStoredAttentionPreferences(): AttentionPreferences {
  try {
    const raw = window.localStorage.getItem(PREFS_STORAGE_KEY);
    if (raw) return normalizePreferences(JSON.parse(raw));
  } catch {
    // SSR, unavailable storage or invalid JSON.
  }
  return normalizePreferences({});
}

export function saveStoredAttentionPreferences(
  prefs: AttentionPreferences,
): void {
  if (typeof window === 'undefined') return;
  try {
    window.localStorage.setItem(PREFS_STORAGE_KEY, JSON.stringify(prefs));
  } catch {
    // 忽略隐私模式写入失败
  }
}

/** 解析 HH:mm 为一天中的分钟数 */
function parseMinutes(hhmm?: string): number | null {
  if (!hhmm) return null;
  const m = /^(\d{1,2}):(\d{2})$/.exec(hhmm.trim());
  if (!m) return null;
  const h = Number(m[1]);
  const min = Number(m[2]);
  if (h < 0 || h > 23 || min < 0 || min > 59) return null;
  return h * 60 + min;
}

/** 判断指定时间是否处于免打扰时段内（支持跨午夜，如 22:00 - 08:30） */
export function isInQuietHours(
  prefs: AttentionPreferencesDto,
  now: Date = new Date(),
): boolean {
  const qh = prefs.quietHours;
  if (!qh?.enabled) return false;
  const start = parseMinutes(qh.start);
  const end = parseMinutes(qh.end);
  if (start === null || end === null || start === end) return false;
  const current = now.getHours() * 60 + now.getMinutes();
  if (start < end) {
    return current >= start && current < end;
  }
  return current >= start || current < end;
}

export function isTemporarilyMuted(
  prefs: AttentionPreferencesDto,
  nowMs: number = Date.now(),
): boolean {
  if (!prefs.mutedUntilUtc) return false;
  const until = Date.parse(prefs.mutedUntilUtc);
  return Number.isFinite(until) && until > nowMs;
}

export function allowsPriority(
  level: AttentionLevel,
  priority: AttentionPriority,
  completion?: AttentionEventInput['completion'],
): boolean {
  if (level === 'muted') return false;
  if (level === 'attention_only') return priority === 'p0';
  if (level === 'smart') return priority !== 'p2' || completion === 'task';
  return level === 'verbose';
}

export function getDesktopNotificationPermission():
  | NotificationPermission
  | 'unsupported' {
  if (
    typeof window === 'undefined' ||
    typeof window.Notification === 'undefined'
  ) {
    return 'unsupported';
  }
  return window.Notification.permission;
}

/** 渐进式授权：仅在用户显式点击切换档位或点击按钮时调用 */
export async function requestDesktopNotificationPermission(): Promise<
  NotificationPermission | 'unsupported'
> {
  if (
    typeof window === 'undefined' ||
    typeof window.Notification === 'undefined'
  ) {
    return 'unsupported';
  }
  if (window.Notification.permission !== 'default') {
    return window.Notification.permission;
  }
  try {
    return await window.Notification.requestPermission();
  } catch {
    return window.Notification.permission;
  }
}

class AttentionNotificationCenter {
  private prefs = loadStoredAttentionPreferences();
  private baselineKeys = new Set<string>();
  private announcedKeys = new Set<string>();
  private lastNotifyAtMs = 0;
  private activeSessionId: string | null = null;
  private activeWorkspaceId: string | null = null;
  private tabId = `tab_${Math.random().toString(36).slice(2, 10)}`;
  private channel: BroadcastChannel | null = null;
  private listeners = new Set<(prefs: AttentionPreferences) => void>();

  constructor() {
    this.initBroadcastChannel();
  }

  private initBroadcastChannel() {
    if (typeof window === 'undefined') return;
    if (typeof window.BroadcastChannel === 'function') {
      try {
        this.channel = new window.BroadcastChannel(BROADCAST_CHANNEL_NAME);
        this.channel.onmessage = (event: MessageEvent) => {
          const data = event.data as
            | { type?: string; eventKey?: string; sender?: string; at?: number }
            | undefined;
          if (!data || data.sender === this.tabId) return;
          if (data.type === 'announced' && data.eventKey) {
            this.announcedKeys.add(data.eventKey);
            if (typeof data.at === 'number') {
              this.lastNotifyAtMs = Math.max(this.lastNotifyAtMs, data.at);
            }
          }
        };
      } catch {
        this.channel = null;
      }
    }
    window.addEventListener('storage', (event) => {
      if (event.key === PREFS_STORAGE_KEY) {
        this.setPreferences(loadStoredAttentionPreferences(), false);
        return;
      }
      if (event.key !== LOCAL_DEDUP_KEY || !event.newValue) return;
      try {
        const data = JSON.parse(event.newValue) as {
          eventKey?: string;
          sender?: string;
          at?: number;
        };
        if (data.sender !== this.tabId && data.eventKey) {
          this.announcedKeys.add(data.eventKey);
          if (typeof data.at === 'number') {
            this.lastNotifyAtMs = Math.max(this.lastNotifyAtMs, data.at);
          }
        }
      } catch {
        // 忽略损坏数据
      }
    });
  }

  private broadcastAnnounced(eventKey: string, at: number) {
    const payload = { type: 'announced', eventKey, sender: this.tabId, at };
    try {
      this.channel?.postMessage(payload);
    } catch {
      // 忽略关闭的 channel
    }
    try {
      window.localStorage.setItem(LOCAL_DEDUP_KEY, JSON.stringify(payload));
    } catch {
      // 忽略存储限制
    }
  }

  getPreferences(): AttentionPreferences {
    return this.prefs;
  }

  setPreferences(
    next: AttentionPreferencesDto & Partial<AttentionPreferences>,
    persist = true,
  ): void {
    this.prefs = normalizePreferences(next, this.prefs.sounds);
    if (persist) {
      saveStoredAttentionPreferences(this.prefs);
    }
    for (const listener of this.listeners) {
      listener(this.prefs);
    }
  }

  subscribe(listener: (prefs: AttentionPreferences) => void): () => void {
    this.listeners.add(listener);
    return () => {
      this.listeners.delete(listener);
    };
  }

  setActiveContext(context: {
    workspaceId?: string | null;
    sessionId?: string | null;
  }): void {
    this.activeWorkspaceId = context.workspaceId ?? null;
    this.activeSessionId = context.sessionId ?? null;
  }

  /** 冷启动静默基线：标记历史已知事件，不播报历史积压 */
  markBaselineKeys(keys: string[]): void {
    for (const key of keys) {
      if (key) this.baselineKeys.add(key);
    }
  }

  /** 重置状态（供单元测试隔离使用） */
  resetForTests(): void {
    this.baselineKeys.clear();
    this.announcedKeys.clear();
    this.lastNotifyAtMs = 0;
    this.activeSessionId = null;
    this.activeWorkspaceId = null;
    this.prefs = normalizePreferences({});
  }

  notify(
    input: AttentionEventInput,
    options?: { nowMs?: number; skipSound?: boolean },
  ): AttentionNotifyResult {
    const nowMs = options?.nowMs ?? Date.now();
    const nowDate = new Date(nowMs);

    // 主动选择静音时不播放，也不弹桌面通知。
    if (this.prefs.level === 'muted') {
      return {
        notified: false,
        soundPlayed: false,
        desktopShown: false,
        reason: 'muted',
      };
    }

    // 档位过滤
    if (!allowsPriority(this.prefs.level, input.priority, input.completion)) {
      return {
        notified: false,
        soundPlayed: false,
        desktopShown: false,
        reason: 'level_filtered',
      };
    }

    // 护栏 7：静音 1 小时 & 免打扰时段
    if (isTemporarilyMuted(this.prefs, nowMs)) {
      return {
        notified: false,
        soundPlayed: false,
        desktopShown: false,
        reason: 'muted_until',
      };
    }
    if (isInQuietHours(this.prefs, nowDate)) {
      return {
        notified: false,
        soundPlayed: false,
        desktopShown: false,
        reason: 'quiet_hours',
      };
    }

    // 护栏 4：冷启动静默基线
    if (this.baselineKeys.has(input.eventKey)) {
      return {
        notified: false,
        soundPlayed: false,
        desktopShown: false,
        reason: 'baseline_known',
      };
    }

    // 护栏 3：多标签去重 + 同事件防重
    if (this.announcedKeys.has(input.eventKey)) {
      return {
        notified: false,
        soundPlayed: false,
        desktopShown: false,
        reason: 'duplicate_key',
      };
    }

    // 护栏 1：焦点感知（前台可见且有焦点）
    const isVisibleFocused =
      typeof document !== 'undefined' &&
      document.visibilityState === 'visible' &&
      (typeof document.hasFocus === 'function' ? document.hasFocus() : true);

    if (
      isVisibleFocused &&
      input.sessionId &&
      this.activeSessionId &&
      input.sessionId === this.activeSessionId
    ) {
      this.announcedKeys.add(input.eventKey);
      return {
        notified: false,
        soundPlayed: false,
        desktopShown: false,
        reason: 'focused_same_session',
      };
    }

    // 护栏 2：15s 全局冷却
    if (
      this.lastNotifyAtMs > 0 &&
      nowMs - this.lastNotifyAtMs < ATTENTION_COOLDOWN_MS
    ) {
      return {
        notified: false,
        soundPlayed: false,
        desktopShown: false,
        reason: 'cooldown',
      };
    }

    this.announcedKeys.add(input.eventKey);
    this.lastNotifyAtMs = nowMs;
    this.broadcastAnnounced(input.eventKey, nowMs);

    let soundPlayed = false;
    let desktopShown = false;

    const scene = input.priority === 'p2' ? 'completion' : 'attention';
    const sound = this.prefs.sounds[scene];
    if (!options?.skipSound && !isVisibleFocused && sound.enabled) {
      soundPlayed = playNotificationSound(
        scene,
        sound.preset,
        this.prefs.soundVolume ?? 0.45,
      );
    }

    // 护栏 1 & 2：仅后台/失焦且已授权时弹出 HTML5 Notification，tag 按工作区折叠
    if (
      !isVisibleFocused &&
      this.prefs.channels?.web !== false &&
      typeof window !== 'undefined' &&
      typeof window.Notification === 'function' &&
      window.Notification.permission === 'granted'
    ) {
      try {
        const ws = input.workspaceId || this.activeWorkspaceId || 'default';
        const body =
          input.pendingCount && input.pendingCount > 1
            ? `有 ${input.pendingCount} 项等待你的确认：${input.body}`
            : input.body;
        const notification = new window.Notification(input.title, {
          body,
          tag: `pudding-attention:${ws}`,
          // The browser's own chime would bypass volume, scene mute and skipSound.
          silent: true,
        });
        notification.onclick = () => {
          try {
            window.focus();
          } catch {
            // 忽略窗口聚焦限制
          }
          input.onClick?.();
          notification.close();
        };
        desktopShown = true;
      } catch {
        // 忽略受限环境
      }
    }

    return {
      notified: soundPlayed || desktopShown,
      soundPlayed,
      desktopShown,
    };
  }
}

export const attentionCenter = new AttentionNotificationCenter();
