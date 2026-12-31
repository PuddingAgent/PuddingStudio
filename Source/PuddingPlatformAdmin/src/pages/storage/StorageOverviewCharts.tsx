import React, { useEffect, useMemo, useRef, useState } from 'react';
import { Typography } from 'antd';
import type { StorageInventoryTrendPoint } from './types';
import { formatBytes } from './api';

// ── 分类固定配色（图标点 + 颜色 + 文字标签同时呈现，不只靠颜色表达）──
export const STORAGE_CLASS_COLORS: Record<string, string> = {
  disk: '#365fc5',
  'diagnostics.debug-payload': '#f5222d',
  'diagnostics.telemetry-raw': '#fa8c16',
  'diagnostics.context-layer-raw': '#faad14',
  'diagnostics.runtime-activity': '#52c41a',
  'browser.code-cache': '#087e8b',
  'diagnostics.logs.verbose': '#13c2c2',
  'diagnostics.logs.error': '#eb2f96',
  'diagnostics.rollups': '#722ed1',
  'code-index.obsolete-scopes': '#2f54eb',
  'storage.redundant-indexes': '#a0d911',
  // 曾经是 #8c8c8c（深灰）：而「未归类」的回退色是 #bfbfbf（浅灰）—— 两个中性灰并排，
  // 而这一类恰好是占比最大的一块（实测 65.46%），看上去就像「一大片没归类」。
  // 占用最大的类必须是彩色，灰只留给「目录没覆盖」。
  'evidence.conversation-events': '#531dab',
  // 以下四类是「仅归因、不可清理」的结构性占用（见 StorageDataClassCatalog）。
  // 不加颜色的话它们会与「未归类」共用 #bfbfbf 回退色，首屏堆叠条就还是看不出构成。
  'platform.conversation-orchestration': '#597ef7',
  'platform.task-orchestration': '#9254de',
  'platform.config-catalog': '#ff7a45',
  'platform.runtime-metadata': '#36cfc9',
  // 保护清单单独成桶（mapper 的 protected）：它们已知且刻意不清理。
  // 不能省这一行——否则会回退成 #bfbfbf，看起来又像「未归类」。
  'protected': '#595959',
};

const FALLBACK_COLOR = '#bfbfbf';

export function classColor(targetId: string): string {
  return STORAGE_CLASS_COLORS[targetId] ?? FALLBACK_COLOR;
}

/** 趋势图几何常量：空态复用同一套尺寸，切换时不出现框架跳动。 */
const TREND_WIDTH = 640;
const TREND_HEIGHT = 180;
const TREND_PADDING = { left: 56, right: 12, top: 10, bottom: 24 };

/** 趋势空态文案：数据点少于 2 个时不画线，否则单点/两点会被误读成暴涨。 */
const TREND_EMPTY_TITLE = '历史快照不足，趋势将从今天开始累计';
const TREND_EMPTY_HINT = '每小时记录一个快照，累计 2 天以上后显示趋势';

/** 趋势堆叠面积图（按天聚合历史快照点，纯 SVG）。 */
export const StorageTrendChart: React.FC<{
  points: StorageInventoryTrendPoint[];
  days: number;
  classNames: Record<string, string>;
}> = ({ points, days, classNames }) => {
  const container = useRef<HTMLDivElement>(null);
  const [width, setWidth] = useState(TREND_WIDTH);
  useEffect(() => {
    if (!container.current || typeof ResizeObserver === 'undefined') return;
    const observer = new ResizeObserver(entries => {
      const measured = Math.floor(entries[0]?.contentRect.width ?? 0);
      if (measured > 0) setWidth(measured);
    });
    observer.observe(container.current);
    return () => observer.disconnect();
  }, []);
  const chart = useMemo(() => {
    // 同天取最后一个点，最多保留 days 天。
    const byDay = new Map<string, StorageInventoryTrendPoint>();
    const cutoff = Date.now() - days * 24 * 3600 * 1000;
    const filtered = points.filter(
      (point) => new Date(point.capturedAtUtc).getTime() >= cutoff,
    );
    for (const point of filtered.sort((a, b) => a.capturedAtUtc.localeCompare(b.capturedAtUtc))) {
      byDay.set(point.capturedAtUtc.slice(0, 10), point);
    }
    const daily = [...byDay.values()]
      .sort((a, b) => a.capturedAtUtc.localeCompare(b.capturedAtUtc))
      // 丢掉合计为 0 的采样日：那是「尚未采样」而不是「用量为 0」。
      // 留着会让 0 → X 的两个点连成一条陡升斜线，被读成暴涨。
      .filter(
        (point) =>
          Object.values(point.classBytes ?? {}).reduce((sum, value) => sum + (value ?? 0), 0) > 0,
      );
    if (daily.length < 2) return null;

    const targetIds = [...new Set(daily.flatMap((point) => Object.keys(point.classBytes)))].filter(
      (id) => id !== '__other__',
    );
    const height = TREND_HEIGHT;
    const padding = TREND_PADDING;
    const plotWidth = width - padding.left - padding.right;
    const plotHeight = height - padding.top - padding.bottom;

    const totals = daily.map((point) =>
      targetIds.reduce((sum, id) => sum + (point.classBytes[id] ?? 0), 0),
    );
    const maxTotal = Math.max(...totals, 1);

    const x = (index: number) =>
      padding.left + (index / (daily.length - 1)) * plotWidth;
    const y = (value: number) => padding.top + plotHeight - (value / maxTotal) * plotHeight;

    // 堆叠：自底向上累积每类。
    // 每个采样日有自己的累计高度。沿同一天的不同分类累加，避免跨天越出坐标轴。
    const cumulative = daily.map(() => 0);
    const layers = targetIds.map((targetId) => {
      const lower: Array<[number, number]> = [];
      const upper: Array<[number, number]> = [];
      daily.forEach((point, index) => {
        lower.push([x(index), y(cumulative[index])]);
        cumulative[index] += point.classBytes[targetId] ?? 0;
        upper.push([x(index), y(cumulative[index])]);
      });
      const path =
        `M ${lower.map(([px, py]) => `${px.toFixed(1)} ${py.toFixed(1)}`).join(' L ')}` +
        ` L ${upper
          .reverse()
          .map(([px, py]) => `${px.toFixed(1)} ${py.toFixed(1)}`)
          .join(' L ')} Z`;
      return { targetId, path };
    });

    return {
      width,
      height,
      padding,
      plotHeight,
      layers,
      daily,
      maxTotal,
      targetIds,
    };
  }, [points, days, width]);

  if (!chart) {
    // 空态：保留坐标轴框架，但绝不渲染折线与面积 —— 单点构不成趋势，
    // 画出来只会被读成「暴涨」。文案说明趋势从什么时候开始出现。
    return (
      <div ref={container} style={{ position: 'relative' }}>
        <svg
          width="100%"
          height={180}
          viewBox={`0 0 ${width} ${TREND_HEIGHT}`}
          role="img"
          aria-label={`${days} 天存储趋势（历史快照不足）`}
          preserveAspectRatio="none"
        >
          <line
            x1={TREND_PADDING.left}
            y1={TREND_PADDING.top}
            x2={TREND_PADDING.left}
            y2={TREND_HEIGHT - TREND_PADDING.bottom}
            stroke="rgba(0,0,0,0.15)"
          />
          <line
            x1={TREND_PADDING.left}
            y1={TREND_HEIGHT - TREND_PADDING.bottom}
            x2={width - TREND_PADDING.right}
            y2={TREND_HEIGHT - TREND_PADDING.bottom}
            stroke="rgba(0,0,0,0.25)"
          />
          <text
            x={TREND_PADDING.left}
            y={TREND_PADDING.top + 4}
            style={{ fontSize: 11, fill: 'currentColor', opacity: 0.75 }}
          >
            —
          </text>
        </svg>
        <div
          style={{
            position: 'absolute',
            inset: 0,
            display: 'flex',
            flexDirection: 'column',
            alignItems: 'center',
            justifyContent: 'center',
            gap: 2,
            pointerEvents: 'none',
          }}
        >
          <Typography.Text type="secondary">{TREND_EMPTY_TITLE}</Typography.Text>
          <Typography.Text type="secondary" style={{ fontSize: 12 }}>
            {TREND_EMPTY_HINT}
          </Typography.Text>
        </div>
      </div>
    );
  }

  return (
    <div ref={container}>
      <svg
        width="100%"
        height={205}
        viewBox={`0 0 ${chart.width} ${chart.height}`}
        role="img"
        aria-label={`${days} 天存储趋势堆叠面积图`}
        preserveAspectRatio="none"
      >
        {chart.layers.map((layer) => (
          <path key={layer.targetId} d={layer.path} fill={classColor(layer.targetId)} opacity={0.85}>
            <title>{`${classNames[layer.targetId] ?? layer.targetId}`}</title>
          </path>
        ))}
        <line
          x1={chart.padding.left}
          y1={chart.height - chart.padding.bottom}
          x2={chart.width - chart.padding.right}
          y2={chart.height - chart.padding.bottom}
          stroke="rgba(0,0,0,0.25)"
        />
        <text
          x={chart.padding.left}
          y={chart.padding.top + 4}
          style={{ fontSize: 11, fill: 'currentColor', opacity: 0.75 }}
        >
          ≈{formatBytes(chart.maxTotal)}
        </text>
        <text
          x={chart.padding.left}
          y={chart.height - 6}
          style={{ fontSize: 11, fill: 'currentColor', opacity: 0.75 }}
        >
          {chart.daily[0].capturedAtUtc.slice(5, 10)}
        </text>
        <text
          x={chart.width - chart.padding.right}
          y={chart.height - 6}
          textAnchor="end"
          style={{ fontSize: 11, fill: 'currentColor', opacity: 0.75 }}
        >
          {chart.daily[chart.daily.length - 1].capturedAtUtc.slice(5, 10)}
        </text>
      </svg>
      <div style={{ display: 'flex', flexWrap: 'wrap', gap: 12, marginTop: 8 }}>
        {chart.targetIds.map((targetId) => (
          <span key={targetId} style={{ display: 'inline-flex', alignItems: 'center', gap: 6 }}>
            <span
              aria-hidden
              style={{
                width: 9,
                height: 9,
                borderRadius: 2,
                background: classColor(targetId),
                display: 'inline-block',
              }}
            />
            <Typography.Text type="secondary" style={{ fontSize: 12 }}>
              {classNames[targetId] ?? targetId}
            </Typography.Text>
          </span>
        ))}
      </div>
    </div>
  );
};
