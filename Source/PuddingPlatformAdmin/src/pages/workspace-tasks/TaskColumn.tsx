import { useVirtualizer } from '@tanstack/react-virtual';
import { Button, Typography } from 'antd';
import React, { useRef } from 'react';
import { formatTaskDisplayKey } from '@/components/tasks/taskDisplay';
import { useTaskBoardStyles } from './styles';
import { TaskCard } from './TaskCard';
import type { TaskActions } from './TaskCard';
import { groups, boardKeys, type progress } from '@/components/tasks/taskProgress';
import type { TaskBoardBucket, TaskDto } from './types';

const { Text } = Typography;

const ESTIMATED_CARD_HEIGHT = 136;

type BoardTone = keyof typeof boardKeys;
const COLUMN_DOT_COLORS: Record<BoardTone, string> = {
  waiting: 'var(--pudding-chat-text-caption)',
  idle: 'var(--pudding-chat-accent)',
  running: 'var(--pudding-status-running)',
  failed: 'var(--pudding-status-error)',
};

export interface TaskBoardRow {
  task: TaskDto;
  children?: TaskDto[];
  info: ReturnType<typeof progress>;
  /** 独立呈现子任务时附带的上级上下文，用于卡片顶部轻量面包屑。 */
  parentContext?: TaskDto;
}

export interface TaskColumnProps {
  tone: BoardTone;
  grouped?: boolean;
  expanded?: string[];
  toggle?: (id: string) => void;
  onChanged?: (task: TaskDto) => void;
  rows: TaskBoardRow[];
  total?: number;
  actions: TaskActions;
  onShowList: (bucket?: TaskBoardBucket) => void;
  agentNameMap?: Record<string, string>;
}

/** One shared catalog cursor. A column with no loaded cards may have a positive total. */
export const TaskColumn: React.FC<TaskColumnProps> = ({
  tone, rows, total, grouped, expanded, toggle, onChanged, actions, onShowList, agentNameMap,
}) => {
  const { styles } = useTaskBoardStyles();
  const parentRef = useRef<HTMLDivElement | null>(null);

  const virtualizer = useVirtualizer({
    count: rows.length,
    getScrollElement: () => parentRef.current,
    estimateSize: () => ESTIMATED_CARD_HEIGHT,
    overscan: 4,
    getItemKey: (index) => rows[index]?.task.taskId ?? index,
  });

  const virtualRows = virtualizer.getVirtualItems();

  return (
    <section className={styles.column} data-testid={`column-shell-${tone}`}>
      <div className={styles.columnHeader}>
        <span
          className={styles.columnDot}
          style={{ background: COLUMN_DOT_COLORS[tone] }}
          aria-hidden="true"
        />
        <h4 style={{ margin: 0, flex: 1 }}>
          <button type="button" className={styles.columnLink}
            aria-label={`在列表中查看${groups[tone]}的任务`}
            onClick={() => onShowList(boardKeys[tone])}>
            <span className={styles.columnTitle}>{groups[tone]}</span>{' '}
            <span
              className={styles.columnCount}
              title={total === undefined ? undefined : grouped ? `含子任务共 ${total} 项，当前展示 ${rows.length} 个任务` : `已加载 ${rows.length} / 共 ${total}`}
            >
              {total ?? '同步中'}
            </span>
          </button>
        </h4>
        {!grouped && total !== undefined && rows.length < total && (
          <Text type="secondary" style={{ fontSize: 11, marginLeft: 'auto' }}>
            已加载 {rows.length} / {total}
          </Text>
        )}
        {grouped && total !== undefined && rows.length > 0 && rows.length < total && (
          <Text type="secondary" style={{ fontSize: 11, marginLeft: 'auto', whiteSpace: 'nowrap' }}>
            当前 {rows.length} 张主卡
          </Text>
        )}
      </div>

      <div
        ref={parentRef}
        className={styles.columnList}
        data-testid={`column-${tone}`}
      >
        {!rows.length && grouped && !!total ? (
          <Button type="link" size="small" onClick={() => onShowList(boardKeys[tone])}>查看此列全部任务</Button>
        ) : total === 0 && !rows.length ? (
          <Button type="link" size="small" onClick={() => onShowList()}>暂无任务 · 查看列表</Button>
        ) : (
          <div
            style={{
              height: virtualizer.getTotalSize(),
              position: 'relative',
              width: '100%',
            }}
          >
            {virtualRows.map((row) => {
              const { task, info, children, parentContext } = rows[row.index];
              const parentLabel = parentContext
                ? `隶属 ${[formatTaskDisplayKey(parentContext), parentContext.title].filter(Boolean).join(' · ')}`
                : undefined;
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
                  {parentContext && parentLabel && (
                    <button
                      type="button"
                      className={styles.cardParentBreadcrumb}
                      data-testid={`parent-breadcrumb-${task.taskId}`}
                      title={parentLabel}
                      onClick={() => actions.onOpen(parentContext)}
                    >
                      {parentLabel}
                    </button>
                  )}
                  <TaskCard
                    task={task}
                    info={info}
                    subtasks={children}
                    expanded={expanded?.includes(task.taskId)}
                    onToggle={() => toggle?.(task.taskId)}
                    onChanged={onChanged}
                    actions={actions}
                    agentNameMap={agentNameMap}
                  />
                </div>
              );
            })}
          </div>
        )}
      </div>
    </section>
  );
};

export default TaskColumn;
