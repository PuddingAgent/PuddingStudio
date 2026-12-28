import { DEFAULT_ATTENTION_PREFERENCES } from '@/services/mobileApi';
import {
  ATTENTION_COOLDOWN_MS,
  attentionCenter,
  isInQuietHours,
  loadStoredAttentionPreferences,
} from './attentionCenter';
import { playNotificationSound } from './notificationSound';

jest.mock('./notificationSound', () => ({
  ...jest.requireActual('./notificationSound'),
  playNotificationSound: jest.fn(),
}));

describe('attentionCenter', () => {
  const originalNotification = window.Notification;
  let mockNotifications: Array<{
    title: string;
    options?: NotificationOptions;
  }>;
  const play = jest.mocked(playNotificationSound);
  const task = {
    eventKey: 'done:1',
    priority: 'p2',
    completion: 'task',
    title: '任务完成',
    body: '完成',
  } as const;
  const approval = {
    eventKey: 'approval:1',
    priority: 'p0',
    title: '请审批',
    body: '确认操作',
  } as const;

  beforeEach(() => {
    localStorage.clear();
    attentionCenter.resetForTests();
    mockNotifications = [];
    play.mockReset().mockImplementation((_, __, volume) => volume > 0);

    class MockNotification {
      static permission: NotificationPermission = 'granted';
      static requestPermission = jest.fn(
        async () => 'granted' as NotificationPermission,
      );
      onclick: (() => void) | null = null;
      close = jest.fn();
      constructor(title: string, options?: NotificationOptions) {
        mockNotifications.push({ title, options });
      }
    }

    Object.defineProperty(window, 'Notification', {
      configurable: true,
      writable: true,
      value: MockNotification,
    });
    Object.defineProperty(document, 'visibilityState', {
      configurable: true,
      value: 'hidden',
    });
    jest.spyOn(document, 'hasFocus').mockReturnValue(false);
  });

  afterEach(() => {
    Object.defineProperty(window, 'Notification', {
      configurable: true,
      writable: true,
      value: originalNotification,
    });
    localStorage.clear();
    jest.restoreAllMocks();
  });

  it('智能提醒默认区分任务完成与需要我，只有详细提醒会播放回复完成音', () => {
    expect(loadStoredAttentionPreferences().level).toBe('smart');
    const reply = { ...task, eventKey: 'reply', completion: 'reply' } as const;
    expect(attentionCenter.notify(reply).reason).toBe('level_filtered');
    expect(attentionCenter.notify(task, { nowMs: 1 }).soundPlayed).toBe(true);
    expect(play).toHaveBeenNthCalledWith(1, 'completion', 'wood', 0.45);
    expect(attentionCenter.notify(approval, { nowMs: 15000 }).reason).toBe(
      'cooldown',
    );
    expect(play).toHaveBeenCalledTimes(1);
    expect(attentionCenter.notify(approval, { nowMs: 15001 }).soundPlayed).toBe(
      true,
    );
    expect(play).toHaveBeenNthCalledWith(2, 'attention', 'bell', 0.45);
    attentionCenter.setPreferences({ level: 'verbose' });
    expect(attentionCenter.notify(reply, { nowMs: 30001 }).soundPlayed).toBe(
      true,
    );
    expect(play).toHaveBeenNthCalledWith(3, 'completion', 'wood', 0.45);
  });

  it('旧版偏好保留显式静音和零音量，坏数据使用安全默认值', () => {
    const key = 'pudding_attention_prefs_v1';
    localStorage.setItem(
      key,
      JSON.stringify({ level: 'muted', soundVolume: 0 }),
    );
    expect(loadStoredAttentionPreferences()).toMatchObject({
      level: 'muted',
      soundVolume: 0,
      sounds: { completion: { enabled: true } },
    });
    localStorage.setItem(
      key,
      JSON.stringify({
        level: 'invalid',
        soundVolume: 5,
        sounds: { attention: { preset: 'invalid' } },
      }),
    );
    expect(loadStoredAttentionPreferences()).toMatchObject({
      level: 'smart',
      soundVolume: 1,
      sounds: { attention: { preset: 'bell' } },
    });
    localStorage.setItem(key, '{');
    expect(loadStoredAttentionPreferences().soundVolume).toBe(0.45);
  });

  it('音量和两个独立开关与音色持久化，服务端回写保留本机选项', () => {
    const sounds = {
      completion: { enabled: false, preset: 'bell' },
      attention: { enabled: true, preset: 'wood' },
    } as const;
    attentionCenter.setPreferences({
      level: 'smart',
      sounds,
      soundVolume: 0.72,
    });
    expect(loadStoredAttentionPreferences()).toMatchObject({
      sounds,
      soundVolume: 0.72,
    });
    attentionCenter.setPreferences({ level: 'smart', soundVolume: 0.65 });
    expect(loadStoredAttentionPreferences().sounds).toEqual(sounds);
    expect(attentionCenter.notify(task, { nowMs: 1 }).soundPlayed).toBe(false);
    expect(mockNotifications[0].options?.silent).toBe(true);
    expect(play).not.toHaveBeenCalled();
    attentionCenter.notify(approval, { nowMs: 15001 });
    expect(play).toHaveBeenCalledWith('attention', 'wood', 0.65);
    attentionCenter.setPreferences({
      level: 'smart',
      sounds: { ...sounds, attention: { ...sounds.attention, enabled: false } },
    });
    expect(
      attentionCenter.notify(
        { ...approval, eventKey: 'other' },
        { nowMs: 30001 },
      ).soundPlayed,
    ).toBe(false);
    expect(play).toHaveBeenCalledTimes(1);
  });

  it('跨标签已播过的事件不会重播，跨午夜免打扰不发声', () => {
    window.dispatchEvent(
      new StorageEvent('storage', {
        key: 'pudding_attention_dedup_last_v1',
        newValue: JSON.stringify({
          eventKey: task.eventKey,
          sender: 'other',
          at: 1,
        }),
      }),
    );
    expect(attentionCenter.notify(task).reason).toBe('duplicate_key');
    attentionCenter.setPreferences({
      level: 'smart',
      quietHours: { enabled: true, start: '22:00', end: '08:30' },
    });
    expect(
      attentionCenter.notify(approval, {
        nowMs: new Date('2026-12-28T23:00:00').getTime(),
      }).reason,
    ).toBe('quiet_hours');
    expect(play).not.toHaveBeenCalled();
  });

  it('选择静音后完全静音且不弹桌面通知', () => {
    attentionCenter.setPreferences({ level: 'muted' });
    const res = attentionCenter.notify({
      eventKey: 'apr:1',
      priority: 'p0',
      workspaceId: 'ws-1',
      title: '需要审批',
      body: '执行命令',
    });
    expect(res.notified).toBe(false);
    expect(res.reason).toBe('muted');
    expect(mockNotifications).toHaveLength(0);
    expect(play).not.toHaveBeenCalled();
  });

  it('attention_only 仅放行 P0，smart 放行 P0/P1，verbose 放行全部', () => {
    const baseTime = 1_700_000_000_000;
    attentionCenter.setPreferences(
      { ...DEFAULT_ATTENTION_PREFERENCES, level: 'attention_only' },
      false,
    );
    expect(
      attentionCenter.notify(
        { eventKey: 'e:p2', priority: 'p2', title: '完成', body: '回复完成' },
        { nowMs: baseTime },
      ).reason,
    ).toBe('level_filtered');

    const p0Res = attentionCenter.notify(
      {
        eventKey: 'e:p0',
        priority: 'p0',
        workspaceId: 'default',
        pendingCount: 3,
        title: '待确认',
        body: '工具审批',
      },
      { nowMs: baseTime },
    );
    expect(p0Res.notified).toBe(true);
    expect(p0Res.desktopShown).toBe(true);
    expect(p0Res.soundPlayed).toBe(true);
    expect(mockNotifications[0].options?.tag).toBe('pudding-attention:default');
    expect(mockNotifications[0].options?.body).toContain('有 3 项等待你的确认');
  });

  it('具备冷启动静默基线、15 秒冷却、前台同会话静默与静音 1 小时护栏', () => {
    const t0 = 1_700_000_100_000;
    attentionCenter.setPreferences(
      { ...DEFAULT_ATTENTION_PREFERENCES, level: 'verbose' },
      false,
    );

    // 1. 冷启动基线不播报
    attentionCenter.markBaselineKeys(['hist:1']);
    expect(
      attentionCenter.notify(
        { eventKey: 'hist:1', priority: 'p0', title: '历史', body: '旧项' },
        { nowMs: t0 },
      ).reason,
    ).toBe('baseline_known');

    // 2. 正常触发后 15s 内触发冷却
    expect(
      attentionCenter.notify(
        { eventKey: 'live:1', priority: 'p0', title: '新项1', body: '内容1' },
        { nowMs: t0 },
      ).notified,
    ).toBe(true);
    expect(
      attentionCenter.notify(
        { eventKey: 'live:2', priority: 'p0', title: '新项2', body: '内容2' },
        { nowMs: t0 + ATTENTION_COOLDOWN_MS - 1000 },
      ).reason,
    ).toBe('cooldown');

    // 3. 前台同会话静默
    Object.defineProperty(document, 'visibilityState', {
      configurable: true,
      value: 'visible',
    });
    jest.spyOn(document, 'hasFocus').mockReturnValue(true);
    attentionCenter.setActiveContext({
      workspaceId: 'ws-a',
      sessionId: 'sess-1',
    });
    expect(
      attentionCenter.notify(
        {
          eventKey: 'live:3',
          priority: 'p0',
          workspaceId: 'ws-a',
          sessionId: 'sess-1',
          title: '同会话',
          body: '无需弹窗',
        },
        { nowMs: t0 + ATTENTION_COOLDOWN_MS + 1000 },
      ).reason,
    ).toBe('focused_same_session');

    // 4. 静音 1 小时拦截
    Object.defineProperty(document, 'visibilityState', {
      configurable: true,
      value: 'hidden',
    });
    jest.spyOn(document, 'hasFocus').mockReturnValue(false);
    attentionCenter.setPreferences(
      {
        ...DEFAULT_ATTENTION_PREFERENCES,
        level: 'verbose',
        mutedUntilUtc: new Date(t0 + 3_600_000).toISOString(),
      },
      false,
    );
    expect(
      attentionCenter.notify(
        { eventKey: 'live:4', priority: 'p0', title: '静音中', body: '拦截' },
        { nowMs: t0 + ATTENTION_COOLDOWN_MS + 2000 },
      ).reason,
    ).toBe('muted_until');
  });

  it('正确判断跨午夜免打扰时段（22:00 - 08:30）', () => {
    const prefs = {
      ...DEFAULT_ATTENTION_PREFERENCES,
      quietHours: { enabled: true, start: '22:00', end: '08:30' },
    };
    expect(isInQuietHours(prefs, new Date('2026-12-26T23:15:00'))).toBe(true);
    expect(isInQuietHours(prefs, new Date('2026-12-27T07:45:00'))).toBe(true);
    expect(isInQuietHours(prefs, new Date('2026-12-27T10:00:00'))).toBe(false);
  });
});
