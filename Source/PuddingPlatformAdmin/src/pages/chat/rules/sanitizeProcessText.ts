interface SanitizeProcessTextOptions {
  compact?: boolean;
  maxLength?: number;
}

export const sanitizeProcessText = (
  text?: unknown,
  options: SanitizeProcessTextOptions = {},
): string => {
  if (typeof text !== 'string') return '';
  const compact = options.compact ?? true;
  let cleaned = text
    .replace(/(?:undefined|null|NaN)+/gi, '')
    .split('\u0000')
    .join('')
    .replace(/[ \t]{2,}/g, ' ')
    .trim();

  cleaned = compact
    ? cleaned.replace(/\s+/g, ' ')
    : cleaned.replace(/\n{3,}/g, '\n\n');

  if (options.maxLength && cleaned.length > options.maxLength) {
    cleaned = `${cleaned.slice(0, options.maxLength).trim()}...`;
  }

  return /^[\s，,。.！!？?：:；;、·]+$/.test(cleaned) ? '' : cleaned;
};

export const getThinkingRawText = (
  items?: readonly { type: string; text?: unknown }[],
): string => {
  const rawText = (items ?? [])
    .filter((item) => item.type === 'thinking')
    .map((item) => (typeof item.text === 'string' ? item.text : ''))
    .join('');
  return sanitizeProcessText(rawText, { compact: false });
};
