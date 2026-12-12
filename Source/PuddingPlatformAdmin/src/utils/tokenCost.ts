/** 模型资源池的单价与用量账本默认以人民币计。只格式化原值，不换汇。 */
export const RMB_SYMBOL = '￥';

export function billingSymbol(currency?: string | null): string {
  const code = currency?.trim().toUpperCase();
  switch (code) {
    case undefined:
    case '':
    case 'CNY':
    case 'RMB':
    case '¥':
    case '￥':
      return RMB_SYMBOL;
    case 'USD':
    case '$':
      return '$';
    default:
      return code + ' ';
  }
}

export function formatTokenCost(
  value: number,
  currency?: string | null,
  precision: 'summary' | 'detail' | 'fixed' | 'compact' = 'summary',
): string {
  if (!Number.isFinite(value) || value < 0) return '—';
  const symbol = billingSymbol(currency);
  const minimum = precision === 'compact' ? 0.01 : 0.0001;
  if (precision !== 'detail' && value > 0 && value < minimum) return `<${symbol}${minimum}`;
  return symbol + value.toLocaleString('en-US', {
    minimumFractionDigits: precision === 'fixed' ? 4 : 2,
    maximumFractionDigits: precision === 'detail' ? 10 : precision === 'compact' ? 2 : 4,
  });
}
