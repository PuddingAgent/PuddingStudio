import {
  playNotificationSound,
  previewNotificationSound,
} from './notificationSound';

describe('合成提示音', () => {
  const original = window.AudioContext;
  const frequency = jest.fn();
  const peak = jest.fn();
  const stop = jest.fn();
  const start = jest.fn();
  const decay = jest.fn();
  const ctx = {
    state: 'suspended',
    currentTime: 10,
    resume: jest.fn(async () => {
      ctx.state = 'running';
    }),
    createOscillator: () => ({
      frequency: { setValueAtTime: frequency },
      connect: jest.fn(),
      start,
      stop,
    }),
    createGain: () => ({
      gain: {
        setValueAtTime: jest.fn(),
        linearRampToValueAtTime: peak,
        exponentialRampToValueAtTime: decay,
      },
      connect: jest.fn(),
    }),
  };
  const create = jest.fn(() => ctx);

  beforeEach(() => {
    jest.clearAllMocks();
    Object.defineProperty(window, 'AudioContext', {
      configurable: true,
      value: create,
    });
    ctx.state = 'suspended';
  });

  afterEach(() => {
    ctx.state = 'closed';
    Object.defineProperty(window, 'AudioContext', {
      configurable: true,
      value: original,
    });
  });

  it('拒绝首次解锁时不排队，按键重试后用同一音频时钟播放两音和短泛音', async () => {
    ctx.resume.mockRejectedValueOnce(new Error('blocked'));
    window.dispatchEvent(new MouseEvent('click'));
    await Promise.resolve();
    expect(playNotificationSound('completion', 'wood', 0.45)).toBe(false);
    expect(start).not.toHaveBeenCalled();
    window.dispatchEvent(new KeyboardEvent('keydown'));
    await Promise.resolve();
    expect(playNotificationSound('completion', 'wood', 0.45)).toBe(true);
    expect(create).toHaveBeenCalledTimes(1);
    expect(ctx.resume).toHaveBeenCalledTimes(2);
    expect(frequency.mock.calls.map(([hz]) => hz)).toEqual([
      523.25, 1046.5, 783.99, 1567.98,
    ]);
    expect(start.mock.calls).toEqual([[10], [10], [10.19], [10.19]]);
    expect(Math.max(...stop.mock.calls.map(([t]) => t))).toBeCloseTo(10.95);
    expect(decay).toHaveBeenCalledTimes(4);
  });

  it('试听直接解锁，清铃按当前音量播放三音，零音量不调度', async () => {
    expect(await previewNotificationSound('attention', 'bell', 0.6)).toBe(true);
    expect(frequency.mock.calls.map(([hz]) => hz)).toEqual([
      659.25,
      659.25 * 2.76,
      880,
      880 * 2.76,
      739.99,
      739.99 * 2.76,
    ]);
    expect(peak.mock.calls[0][0]).toBeCloseTo(0.6 * 0.25 * 0.95);
    expect(Math.max(...stop.mock.calls.map(([t]) => t))).toBeCloseTo(11.1);
    expect(await previewNotificationSound('completion', 'wood', 0)).toBe(false);
    expect(start).toHaveBeenCalledTimes(6);
  });
});
