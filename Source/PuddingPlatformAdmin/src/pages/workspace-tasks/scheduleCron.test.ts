import {
  buildCronFromPreset,
  describeCronSchedule,
  formatTimeInTimeZone,
  parseCronToPreset,
} from './scheduleCron';

describe('scheduleCron 双向转换与中文摘要', () => {
  it('每小时 / 每天 / 每周 / 每月预设与 5 段 Cron 双向同步', () => {
    expect(
      buildCronFromPreset({
        mode: 'hourly',
        minute: 15,
        hour: 9,
        daysOfWeek: [1],
        dayOfMonth: 1,
        customCron: '',
      }),
    ).toBe('15 * * * *');
    expect(parseCronToPreset('15 * * * *')).toMatchObject({
      mode: 'hourly',
      minute: 15,
    });

    expect(
      buildCronFromPreset({
        mode: 'daily',
        minute: 30,
        hour: 9,
        daysOfWeek: [1],
        dayOfMonth: 1,
        customCron: '',
      }),
    ).toBe('30 9 * * *');
    expect(parseCronToPreset('30 9 * * *')).toMatchObject({
      mode: 'daily',
      hour: 9,
      minute: 30,
    });

    expect(
      buildCronFromPreset({
        mode: 'weekly',
        minute: 0,
        hour: 10,
        daysOfWeek: [5, 1, 3],
        dayOfMonth: 1,
        customCron: '',
      }),
    ).toBe('0 10 * * 1,3,5');
    expect(parseCronToPreset('0 10 * * 1,3,5')).toMatchObject({
      mode: 'weekly',
      hour: 10,
      minute: 0,
      daysOfWeek: [1, 3, 5],
    });
    expect(parseCronToPreset('0 9 * * 1-5')).toMatchObject({
      mode: 'weekly',
      hour: 9,
      minute: 0,
      daysOfWeek: [1, 2, 3, 4, 5],
    });
    expect(parseCronToPreset('0 8 * * 7')).toMatchObject({
      mode: 'weekly',
      hour: 8,
      minute: 0,
      daysOfWeek: [0],
    });

    expect(
      buildCronFromPreset({
        mode: 'monthly',
        minute: 45,
        hour: 18,
        daysOfWeek: [1],
        dayOfMonth: 15,
        customCron: '',
      }),
    ).toBe('45 18 15 * *');
    expect(parseCronToPreset('45 18 15 * *')).toMatchObject({
      mode: 'monthly',
      dayOfMonth: 15,
      hour: 18,
      minute: 45,
    });
  });

  it('复杂或非法表达式回落为 custom 模式并保留原文', () => {
    expect(parseCronToPreset('*/10 * * * *')).toMatchObject({
      mode: 'custom',
      customCron: '*/10 * * * *',
    });
    expect(parseCronToPreset('invalid cron')).toMatchObject({
      mode: 'custom',
      customCron: 'invalid cron',
    });
    expect(
      buildCronFromPreset({
        mode: 'custom',
        minute: 0,
        hour: 9,
        daysOfWeek: [1],
        dayOfMonth: 1,
        customCron: '  */15 9-18 * * 1-5  ',
      }),
    ).toBe('*/15 9-18 * * 1-5');
  });

  it('生成易读中文周期描述', () => {
    expect(describeCronSchedule('15 * * * *')).toBe('每小时第 15 分');
    expect(describeCronSchedule('0 9 * * *')).toBe('每天 09:00');
    expect(describeCronSchedule('0 9 * * 1-5')).toBe('工作日（周一至周五）09:00');
    expect(describeCronSchedule('30 10 * * 1,3,5')).toBe('每周一、三、五 10:30');
    expect(describeCronSchedule('0 8 1 * *')).toBe('每月 1 日 08:00');
    expect(describeCronSchedule('*/10 * * * *')).toBe('每 10 分钟');
  });

  it('按目标时区格式化 UTC 时间', () => {
    const shanghai = formatTimeInTimeZone('2026-12-26T01:00:00Z', 'Asia/Shanghai');
    expect(shanghai).toContain('2026-12-26 09:00:00');
    const utc = formatTimeInTimeZone('2026-12-26T01:00:00Z', 'UTC');
    expect(utc).toContain('2026-12-26 01:00:00');
    expect(formatTimeInTimeZone(undefined, 'Asia/Shanghai')).toBe('—');
  });
});
