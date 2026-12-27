import {
  CloseOutlined,
  FileTextOutlined,
  FolderOutlined,
  WarningOutlined,
} from '@ant-design/icons';
import { Button, Popover, Progress, Segmented } from 'antd';
import { createStyles } from 'antd-style';
import React, { useMemo } from 'react';
import {
  applyTrim,
  availableTrims,
  computeUsage,
  effectiveText,
  formatSize,
  formatTokens,
  hasMixedVersions,
  itemBytes,
  itemTokens,
  versionSources,
  type DraftReference,
  type TrimAction,
} from './referenceDrafts';
import type { ReferenceScope } from './resourceRef';

const TRIM_LABEL: Record<TrimAction, string> = {
  summary: '一键裁剪为头尾摘要',
  selection: '仅保留选中行',
  remove: '移除',
};

const useStyles = createStyles(({ css, token }) => ({
  root: css`
    display: flex;
    flex-direction: column;
    gap: 6px;
    padding: 8px 12px 4px;
    max-height: 30vh;
    overflow: auto;
    overflow-wrap: anywhere;
    font-size: 12px;
    color: ${token.colorTextSecondary};
  `,
  chips: css`
    display: flex;
    flex-wrap: wrap;
    gap: 6px;
  `,
  chip: css`
    display: inline-flex;
    align-items: center;
    max-width: min(260px, 100%);
    border: 1px solid ${token.colorBorderSecondary};
    border-radius: 999px;
    background: ${token.colorFillQuaternary};
    color: ${token.colorText};
    &[data-largest='true'] {
      border-color: ${token.colorWarning};
      background: ${token.colorWarningBg};
    }
    &[data-stale='true'] {
      border-style: dashed;
    }
    button {
      all: unset;
      cursor: pointer;
      display: inline-flex;
      align-items: center;
      gap: 4px;
      padding: 2px 8px;
      border-radius: 999px;
      min-width: 0;
      &:focus-visible {
        outline: 2px solid ${token.colorPrimary};
      }
    }
    button:first-child {
      padding-right: 2px;
      overflow: hidden;
      text-overflow: ellipsis;
      white-space: nowrap;
      span:last-child {
        overflow: hidden;
        text-overflow: ellipsis;
      }
    }
    button:last-child {
      color: ${token.colorTextTertiary};
      &:hover {
        color: ${token.colorError};
      }
    }
  `,
  meter: css`
    display: flex;
    align-items: center;
    gap: 8px;
    flex-wrap:wrap;
    .ant-progress {
      flex: 0 0 120px;
      margin: 0;
      line-height: 1;
    }
  `,
  warn: css`
    display: flex;
    flex-wrap: wrap;
    align-items: center;
    gap: 6px;
    padding: 6px 8px;
    border-radius: 8px;
    color: ${token.colorWarningText};
    background: ${token.colorWarningBg};
    button {
      all: unset;
      cursor: pointer;
      padding: 0 8px;
      border-radius: 6px;
      border: 1px solid ${token.colorWarningBorder};
      &:hover {
        background: ${token.colorWarningBgHover};
      }
      &:focus-visible {
        outline: 2px solid ${token.colorPrimary};
      }
    }
  `,
  note: css`
    color: ${token.colorWarningText};
  `,
  pop: css`
    width: 360px;
    overflow-wrap: anywhere;
    max-width: 80vw;
    display: flex;
    flex-direction: column;
    gap: 6px;
    pre {
      margin: 0;
      max-height: 180px;
      overflow: auto;
      padding: 8px;
      border-radius: 6px;
      background: ${token.colorFillQuaternary};
      font: 12px/1.5 'Cascadia Code', Consolas, monospace;
      white-space: pre-wrap;
      word-break: break-all;
    }
  `,
}));

function ReferencePreview({
  item,
  onChange,
}: {
  item: DraftReference;
  onChange: (next: DraftReference) => void;
}) {
  const { styles } = useStyles();
  const text = effectiveText(item);
  const anchored = !!item.ref.anchor?.startLine;
  return (
    <div className={styles.pop} data-testid="reference-preview">
      <strong>{item.ref.stableId}</strong>
      <span>
        {item.ref.versionRef ?? '当前工作树'} · 约{' '}
        {formatTokens(itemTokens(item))} tokens · {formatSize(itemBytes(item))}
        {item.redactions ? ` · 已脱敏 ${item.redactions} 处` : ''}
        {item.truncated && item.content !== undefined
          ? ' · 内容过长已截断'
          : ''}
      </span>
      {item.content !== undefined ? (
        <>
          <span>实际发送内容预览：</span>
          <pre>{text || '（空）'}</pre>
        </>
      ) : (
        <span>
          目录引用，{item.truncated ? '至少' : '共'} {item.fileCount ?? '若干'}{' '}
          个文件，智能体按需读取。
        </span>
      )}
      <span>
        {item.policy === 'snapshot'
          ? '固定版本，源文件变更后需重新选择'
          : '仅引用目录路径'}
      </span>
      {item.content !== undefined && (
        <Segmented
          size="small"
          value={item.scope}
          options={[
            anchored
              ? { label: '选中行', value: 'selection' }
              : { label: '完整', value: 'full' },
            { label: '摘要', value: 'summary' },
          ]}
          onChange={(v) => onChange({ ...item, scope: v as ReferenceScope })}
        />
      )}
    </div>
  );
}

/**
 * 输入框上方的引用芯片与上下文管理器：可见、可移除、可预览，
 * 展示体积占比；≥80% 高亮体积最大的条目并给出一键裁剪。
 */
export function ContextManager({
  items,
  onChange,
  onOpen,
  onTask,
  baseTokens = 0,
  limitTokens,
}: {
  items: DraftReference[];
  onChange: (next: DraftReference[]) => void;
  onTask?: () => void;
  onOpen?: (item: DraftReference) => void;
  baseTokens?: number;
  limitTokens?: number;
}) {
  const { styles } = useStyles();
  const usage = useMemo(
    () => computeUsage(items, baseTokens, limitTokens),
    [items, baseTokens, limitTokens],
  );
  if (!items.length) return null;
  const largest = usage.warn
    ? items.find((i) => i.id === usage.largestId)
    : undefined;
  const percent = Math.round(usage.ratio * 100);
  const trims = largest ? availableTrims(largest) : [];
  const update = (next: DraftReference) =>
    onChange(items.map((i) => (i.id === next.id ? next : i)));
  return (
    <section
      className={styles.root}
      aria-label={`引用材料 ${items.length} 项`}
      data-testid="context-manager"
    >
      <div className={styles.chips}>
        {items.map((item) => (
          <span
            key={item.id}
            className={styles.chip}
            data-testid="reference-chip"
            data-largest={item.id === largest?.id}
          >
            <Popover
              trigger={['hover', 'focus']}
              mouseEnterDelay={0.35}
              placement="topLeft"
              content={<ReferencePreview item={item} onChange={update} />}
            >
              <button
                type="button"
                title={`${item.ref.stableId} · 点击在并排副栏查看原文`}
                aria-label={`查看引用 ${item.label}`}
                onMouseDown={(e) => e.preventDefault()}
                onClick={() => onOpen?.(item)}
              >
                {item.ref.resourceType === 'directory' ? (
                  <FolderOutlined />
                ) : (
                  <FileTextOutlined />
                )}
                <span>
                  {item.label}
                  {item.redactions > 0 ? ' · 已脱敏' : ''}
                  {item.truncated && item.content !== undefined
                    ? ' · 已截断'
                    : ''}
                  {item.scope === 'summary' ? ' · 摘要' : ''}
                </span>
              </button>
            </Popover>
            <button
              type="button"
              aria-label={`移除引用 ${item.label}`}
              onClick={() => onChange(items.filter((i) => i.id !== item.id))}
            >
              <CloseOutlined />
            </button>
          </span>
        ))}
      </div>
      {hasMixedVersions(items) && (
        <span className={styles.note} role="note">
          <WarningOutlined /> 含跨版本材料，已标注来源：
          {versionSources(items).join('、')}
        </span>
      )}
      <div className={styles.meter}>
        {onTask && (
          <Button type="link" size="small" onClick={onTask}>
            用引用创建任务
          </Button>
        )}
        <Progress
          percent={Math.min(100, percent)}
          size="small"
          showInfo={false}
          status={usage.warn ? 'exception' : 'normal'}
          aria-label="上下文占比"
        />
        <span data-testid="context-usage">
          上下文占比 {percent}%（引用约 {formatTokens(usage.refTokens)} tokens ·{' '}
          {formatSize(usage.refBytes)}，估算）
        </span>
      </div>
      {largest && (
        <div className={styles.warn} role="alert" data-testid="context-warning">
          <span>
            上下文已接近上限，「{largest.label}」体积最大（约占引用的{' '}
            {Math.round(usage.largestShare * 100)}%）。
          </span>
          {trims.map((action) => (
            <button
              key={action}
              type="button"
              onClick={() => onChange(applyTrim(items, largest.id, action))}
            >
              {TRIM_LABEL[action]}
            </button>
          ))}
        </div>
      )}
    </section>
  );
}
