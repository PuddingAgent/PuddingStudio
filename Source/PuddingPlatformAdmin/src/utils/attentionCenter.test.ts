import {
  ATTENTION_COOLDOWN_MS,
  attentionCenter,
  isInQuietHours,
} from './attentionCenter';
import { DEFAULT_ATTENTION_PREFERENCES } from '@/services/mobileApi';

describe('attentionCenter', () => {
  const originalNotification = window.Notification;
  const originalAudio = window.Audio;
  let mockNotifications: Array<{ title: string; options?: NotificationOptions }>;
  let audioPlayMock: jest.Mock;

  beforeEach(() => {
    attentionCenter.resetForTests();
    mockNotifications = [];
    audioPlayMock = jest.fn(() => Promise.resolve());

    class MockNotification {
      static permission: NotificationPermission = 'granted';
      static requestPermission = jest.fn(async () => 'granted' as NotificationPermission);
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
    Object.defineProperty(window, 'Audio', {
      configurable: true,
      writable: true,
      value: jest.fn(() => ({ volume: 1, play: audioPlayMock })),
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
    Object.defineProperty(window, 'Audio', {
      configurable: true,
      writable: true,
      value: originalAudio,
    });
    jest.restoreAllMocks();
  });

  it('默认档位为 muted（禁止提示音提醒），完全静音且不弹桌面通知', () => {
    expect(attentionCenter.getPreferences().level).toBe('muted');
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
    expect(audioPlayMock).not.toHaveBeenCalled();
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
    attentionCenter.setActiveContext({ workspaceId: 'ws-a', sessionId: 'sess-1' });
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
