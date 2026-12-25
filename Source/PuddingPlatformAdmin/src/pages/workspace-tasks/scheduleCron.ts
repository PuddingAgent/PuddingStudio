import dayjs from 'dayjs';

export type CronPresetMode = 'hourly' | 'daily' | 'weekly' | 'monthly' | 'custom';

export interface CronPresetState {
  mode: CronPresetMode;
  minute: number;
  hour: number;
  daysOfWeek: number[];
  dayOfMonth: number;
  customCron: string;
}

export const DEFAULT_SCHEDULE_TIMEZONE = 'Asia/Shanghai';

export const COMMON_TIMEZONES: ReadonlyArray<{ value: string; label: string }> = [
  { value: 'Asia/Shanghai', label: '中国标准时间 · 上海（UTC+8）' },
  { value: 'Asia/Hong_Kong', label: '香港时间（UTC+8）' },
  { value: 'Asia/Taipei', label: '台北时间（UTC+8）' },
  { value: 'Asia/Singapore', label: '新加坡时间（UTC+8）' },
  { value: 'Asia/Tokyo', label: '东京时间（UTC+9）' },
  { value: 'UTC', label: '协调世界时（UTC）' },
  { value: 'America/New_York', label: '美国东部 · 纽约' },
  { value: 'America/Los_Angeles', label: '美国西部 · 洛杉矶' },
  { value: 'Europe/London', label: '欧洲 · 伦敦' },
  { value: 'Europe/Berlin', label: '欧洲 · 柏林' },
];

export const WEEKDAY_OPTIONS: ReadonlyArray<{ value: number; label: string; short: string }> = [
  { value: 1, label: '周一', short: '一' },
  { value: 2, label: '周二', short: '二' },
  { value: 3, label: '周三', short: '三' },
  { value: 4, label: '周四', short: '四' },
  { value: 5, label: '周五', short: '五' },
  { value: 6, label: '周六', short: '六' },
  { value: 0, label: '周日', short: '日' },
];

export const DEFAULT_CRON_PRESET: CronPresetState = {
  mode: 'daily',
  minute: 0,
  hour: 9,
  daysOfWeek: [1],
  dayOfMonth: 1,
  customCron: '0 9 * * *',
};

function pad2(value: number): string {
  return String(Math.max(0, Math.floor(value))).padStart(2, '0');
}

function clampInt(value: number, min: number, max: number): number {
  if (!Number.isFinite(value)) return min;
  return Math.min(max, Math.max(min, Math.trunc(value)));
}

function parseStrictInt(part: string, min: number, max: number): number | null {
  if (!/^\d+$/.test(part)) return null;
  const num = Number.parseInt(part, 10);
  if (num < min || num > max) return null;
  return num;
}

function normalizeWeekdays(days: number[]): number[] {
  const unique = Array.from(
    new Set(
      days
        .map((day) => (day === 7 ? 0 : day))
        .filter((day) => Number.isInteger(day) && day >= 0 && day <= 6),
    ),
  );
  unique.sort((a, b) => a - b);
  return unique;
}

function parseWeekdayList(field: string): number[] | null {
  if (!field || field === '*') return null;
  const items = field.split(',');
  const result: number[] = [];
  for (const item of items) {
    const rangeMatch = /^(\d+)-(\d+)$/.exec(item);
    if (rangeMatch) {
      const start = parseStrictInt(rangeMatch[1], 0, 7);
      const end = parseStrictInt(rangeMatch[2], 0, 7);
      if (start === null || end === null || start > end) return null;
      for (let d = start; d <= end; d += 1) {
        result.push(d === 7 ? 0 : d);
      }
      continue;
    }
    const single = parseStrictInt(item, 0, 7);
    if (single === null) return null;
    result.push(single === 7 ? 0 : single);
  }
  const normalized = normalizeWeekdays(result);
  return normalized.length > 0 ? normalized : null;
}

/** 根据可视化预设状态生成标准 5 段 Cron 表达式（分 时 日 月 周）。 */
export function buildCronFromPreset(state: CronPresetState): string {
  const minute = clampInt(state.minute, 0, 59);
  const hour = clampInt(state.hour, 0, 23);
  const dayOfMonth = clampInt(state.dayOfMonth, 1, 31);
  switch (state.mode) {
    case 'hourly':
      return `${minute} * * * *`;
    case 'daily':
      return `${minute} ${hour} * * *`;
    case 'weekly': {
      const days = normalizeWeekdays(state.daysOfWeek);
      const effective = days.length > 0 ? days : [1];
      return `${minute} ${hour} * * ${effective.join(',')}`;
    }
    case 'monthly':
      return `${minute} ${hour} ${dayOfMonth} * *`;
    case 'custom':
    default:
      return state.customCron.trim();
  }
}

/** 将标准 5 段 Cron 表达式反向解析为可视化预设状态；无法映射到预设时回落为 custom。 */
export function parseCronToPreset(cronExpression: string): CronPresetState {
  const trimmed = cronExpression.trim();
  const base: CronPresetState = {
    ...DEFAULT_CRON_PRESET,
    customCron: trimmed,
  };
  const parts = trimmed.split(/\s+/).filter(Boolean);
  if (parts.length !== 5) {
    return { ...base, mode: 'custom' };
  }
  const [minPart, hourPart, domPart, monPart, dowPart] = parts;
  const minute = parseStrictInt(minPart, 0, 59);
  if (minute === null || monPart !== '*') {
    return { ...base, mode: 'custom' };
  }

  // 每小时：m * * * *
  if (hourPart === '*' && domPart === '*' && dowPart === '*') {
    return {
      ...base,
      mode: 'hourly',
      minute,
    };
  }

  const hour = parseStrictInt(hourPart, 0, 23);
  if (hour === null) {
    return { ...base, mode: 'custom' };
  }

  // 每天：m h * * *
  if (domPart === '*' && dowPart === '*') {
    return {
      ...base,
      mode: 'daily',
      minute,
      hour,
    };
  }

  // 每周：m h * * dow
  if (domPart === '*' && dowPart !== '*') {
    const days = parseWeekdayList(dowPart);
    if (days) {
      return {
        ...base,
        mode: 'weekly',
        minute,
        hour,
        daysOfWeek: days,
      };
    }
  }

  // 每月：m h dom * *
  if (domPart !== '*' && dowPart === '*') {
    const dom = parseStrictInt(domPart, 1, 31);
    if (dom !== null) {
      return {
        ...base,
        mode: 'monthly',
        minute,
        hour,
        dayOfMonth: dom,
      };
    }
  }

  return { ...base, mode: 'custom' };
}

/** 将 5 段 Cron 表达式格式化为易读中文周期摘要。 */
export function describeCronSchedule(cronExpression: string): string {
  const trimmed = cronExpression.trim();
  if (!trimmed) return '未设置周期';
  const preset = parseCronToPreset(trimmed);
  if (preset.mode === 'hourly') {
    return `每小时第 ${pad2(preset.minute)} 分`;
  }
  if (preset.mode === 'daily') {
    return `每天 ${pad2(preset.hour)}:${pad2(preset.minute)}`;
  }
  if (preset.mode === 'weekly') {
    const key = preset.daysOfWeek.join(',');
    const time = `${pad2(preset.hour)}:${pad2(preset.minute)}`;
    if (key === '1,2,3,4,5') return `工作日（周一至周五）${time}`;
    if (key === '0,6') return `每周末 ${time}`;
    if (preset.daysOfWeek.length === 7) return `每天 ${time}`;
    const order = [1, 2, 3, 4, 5, 6, 0];
    const shortMap = new Map(WEEKDAY_OPTIONS.map((item) => [item.value, item.short]));
    const ordered = order.filter((d) => preset.daysOfWeek.includes(d));
    const names = ordered.map((d) => shortMap.get(d) ?? String(d)).join('、');
    return `每周${names} ${time}`;
  }
  if (preset.mode === 'monthly') {
    return `每月 ${preset.dayOfMonth} 日 ${pad2(preset.hour)}:${pad2(preset.minute)}`;
  }

  const parts = trimmed.split(/\s+/);
  if (parts.length === 5) {
    const [minPart, hourPart, domPart, monPart, dowPart] = parts;
    const minStep = /^\*\/(\d+)$/.exec(minPart);
    if (minStep && hourPart === '*' && domPart === '*' && monPart === '*' && dowPart === '*') {
      return `每 ${minStep[1]} 分钟`;
    }
    const hourStep = /^\*\/(\d+)$/.exec(hourPart);
    const fixedMin = parseStrictInt(minPart, 0, 59);
    if (fixedMin !== null && hourStep && domPart === '*' && monPart === '*' && dowPart === '*') {
      return `每 ${hourStep[1]} 小时第 ${pad2(fixedMin)} 分`;
    }
  }

  return `自定义（${trimmed}）`;
}

/** 按目标 IANA 时区格式化 UTC ISO 时间为本地可读时间字符串。 */
export function formatTimeInTimeZone(
  isoUtc?: string,
  timeZoneId: string = DEFAULT_SCHEDULE_TIMEZONE,
  withWeekday = false,
): string {
  if (!isoUtc) return '—';
  const date = new Date(isoUtc);
  if (Number.isNaN(date.getTime())) return '—';
  try {
    const parts = new Intl.DateTimeFormat('zh-CN', {
      timeZone: timeZoneId || DEFAULT_SCHEDULE_TIMEZONE,
      year: 'numeric',
      month: '2-digit',
      day: '2-digit',
      hour: '2-digit',
      minute: '2-digit',
      second: '2-digit',
      weekday: withWeekday ? 'short' : undefined,
      hour12: false,
    }).formatToParts(date);
    const get = (type: string) =>
      parts.find((part) => part.type === type)?.value ?? '';
    const hourRaw = get('hour');
    const hour = hourRaw === '24' ? '00' : hourRaw;
    const formatted = `${get('year')}-${get('month')}-${get('day')} ${hour}:${get('minute')}:${get('second')}`;
    if (withWeekday) {
      const weekday = get('weekday');
      return weekday ? `${formatted}（${weekday}）` : formatted;
    }
    return formatted;
  } catch {
    return dayjs(date).format('YYYY-MM-DD HH:mm:ss');
  }
}
