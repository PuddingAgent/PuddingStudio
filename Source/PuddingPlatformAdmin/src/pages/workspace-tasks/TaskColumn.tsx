import { useVirtualizer } from '@tanstack/react-virtual';
import { Button, Spin, Typography } from 'antd';
import React, { useRef } from 'react';
import { useTaskBoardStyles } from './styles';
import { TaskCard } from './TaskCard';
import type { TaskActions } from './TaskCard';
import {
  BOARD_COLUMN_LABELS,
  type BoardColumnWire,
  type ColumnSlice,
} from './types';

const { Text } = Typography;

const ESTIMATED_CARD_HEIGHT = 136;

const COLUMN_DOT_COLORS: Record<BoardColumnWire, string> = {
  Backlog: 'var(--pudding-chat-text-caption)',
  Todo: 'var(--pudding-chat-accent)',
  InProgress: 'var(--pudding-status-running)',
  Done: 'var(--pudding-status-success)',
  Failed: 'var(--pudding-status-error)',
};

export interface TaskColumnProps {
  column: BoardColumnWire;
  label?: string;
  syncing?: boolean;
  slice: ColumnSlice;
  actions: TaskActions;
  onLoadMore: (column: BoardColumnWire) => void;
  agentNameMap?: Record<string, string>;
}

/** 列内虚拟列表 + “加载更多” + 空态。 */
export const TaskColumn: React.FC<TaskColumnProps> = ({
  column,
  label,
  syncing,
  slice,
  actions,
  onLoadMore,
  agentNameMap,
}) => {
  const { styles } = useTaskBoardStyles();
  const parentRef = useRef<HTMLDivElement | null>(null);

  const virtualizer = useVirtualizer({
    count: slice.items.length,
    getScrollElement: () => parentRef.current,
    estimateSize: () => ESTIMATED_CARD_HEIGHT,
    overscan: 4,
    getItemKey: (index) => slice.items[index]?.taskId ?? index,
  });

  const virtualRows = virtualizer.getVirtualItems();

  return (
    <div className={styles.column} data-testid={`column-shell-${column}`}>
      <div className={styles.columnHeader}>
        <span
          className={styles.columnDot}
          style={{ background: COLUMN_DOT_COLORS[column] }}
          aria-hidden="true"
        />
        <span className={styles.columnTitle}>{label ?? BOARD_COLUMN_LABELS[column]}</span>
        <span
          className={styles.columnCount}
          title={syncing ? undefined : `已加载 ${slice.items.length} / 共 ${slice.totalCount}`}
        >
          {syncing ? '同步中' : slice.totalCount}
        </span>
        {slice.items.length < slice.totalCount && (
          <Text type="secondary" style={{ fontSize: 11, marginLeft: 'auto' }}>
            已加载 {slice.items.length}
          </Text>
        )}
      </div>

      <div
        ref={parentRef}
        className={styles.columnList}
        data-testid={`column-${column}`}
      >
        {slice.loading ? (
          <div style={{ textAlign: 'center', padding: 24 }}>
            <Spin />
          </div>
        ) : slice.items.length === 0 ? (
          <div className={styles.columnEmpty}>{syncing ? '同步中' : '暂无任务'}</div>
        ) : (
          <div
            style={{
              height: virtualizer.getTotalSize(),
              position: 'relative',
              width: '100%',
            }}
          >
            {virtualRows.map((row) => {
              const task = slice.items[row.index];
              return (
                <div
                  key={row.key}
                  data-index={row.index}
                  ref={virtualizer.measureElement}
                  className={styles.cardRowWrap}
                  style={{
                    position: 'absolute',
                    top: 0,
                    left: 0,
                    width: '100%',
                    transform: `translateY(${row.start}px)`,
                  }}
                >
                  <TaskCard
                    task={task}
                    actions={actions}
                    agentNameMap={agentNameMap}
                  />
                </div>
              );
            })}
          </div>
        )}
      </div>

      {slice.hasMore && (
        <Button
          type="link"
          size="small"
          block
          loading={slice.loadingMore}
          onClick={() => onLoadMore(column)}
          style={{ marginTop: 4 }}
        >
          加载更多
        </Button>
      )}
    </div>
  );
};

export default TaskColumn;
