import * as React from 'react';
import { useState } from 'react';
import { Button, Checkbox, Popover, Space } from 'antd';
import type { ColumnsType } from 'antd/es/table';
import type { TaskDto } from './types';
import { TASK_SORT_OPTIONS, type TaskSortMode } from './workbench';

// v2 存储键：避免旧本地缓存盖掉 V2.3 默认降噪列设置
export const HIDDEN_COLUMNS_STORAGE_KEY = 'pudding.taskTable.hiddenColumns.v2';
export const DEFAULT_HIDDEN_COLUMNS: readonly string[] = [
  'status',
  'wave',
  'dependencies',
  'parallelGroup',
  'due',
  'updatedAt',
];

const SORT_STORAGE_PREFIX = 'pudding.taskTable.sortMode.v1.';
const VALID_SORT_MODES = new Set<string>(TASK_SORT_OPTIONS.map((o) => o.value));

function readHidden(): string[] {
  try {
    const raw = localStorage.getItem(HIDDEN_COLUMNS_STORAGE_KEY);
    if (raw === null) return [...DEFAULT_HIDDEN_COLUMNS];
    const value: unknown = JSON.parse(raw);
    return Array.isArray(value)
      ? value.filter((v): v is string => typeof v === 'string' && v !== 'title')
      : [...DEFAULT_HIDDEN_COLUMNS];
  } catch {
    return [...DEFAULT_HIDDEN_COLUMNS];
  }
}

function readSortMode(workspaceId: string): TaskSortMode {
  try {
    const value = localStorage.getItem(SORT_STORAGE_PREFIX + workspaceId);
    if (value && VALID_SORT_MODES.has(value)) return value as TaskSortMode;
  } catch {
    /* Storage can be disabled. */
  }
  return 'number_desc';
}

export function useTaskSortPreference(workspaceId: string) {
  const key = SORT_STORAGE_PREFIX + workspaceId;
  const [saved, setSaved] = useState<{ key: string; mode: TaskSortMode }>(() => ({
    key,
    mode: readSortMode(workspaceId),
  }));
  const mode = saved.key === key ? saved.mode : readSortMode(workspaceId);
  function setMode(next: TaskSortMode) {
    setSaved({ key, mode: next });
    try {
      localStorage.setItem(key, next);
    } catch {
      /* Storage can be disabled. */
    }
  }
  return [mode, setMode] as const;
}

export function compareTaskDates(left?: string, right?: string) {
  const a = Date.parse(left || '');
  const b = Date.parse(right || '');
  if (!Number.isFinite(a)) return Number.isFinite(b) ? 1 : 0;
  if (!Number.isFinite(b)) return -1;
  return a - b;
}

export function useTaskTableView(columns: ColumnsType<TaskDto>) {
  const [hidden, setHidden] = useState<string[]>(readHidden);
  function update(keys: string[]) {
    setHidden(keys);
    try {
      localStorage.setItem(HIDDEN_COLUMNS_STORAGE_KEY, JSON.stringify(keys));
    } catch {
      /* Storage can be disabled. */
    }
  }
  const settings = (
    <Popover
      title="显示列"
      trigger="click"
      content={
        <Space direction="vertical">
          {columns
            .filter((c) => c.key && c.key !== 'title')
            .map((c) => {
              const key = String(c.key);
              return (
                <Checkbox
                  key={key}
                  checked={!hidden.includes(key)}
                  onChange={(e) =>
                    update(
                      e.target.checked
                        ? hidden.filter((id) => id !== key)
                        : [...hidden, key],
                    )
                  }
                >
                  {String(c.title)}
                </Checkbox>
              );
            })}
          <Button
            type="link"
            size="small"
            onClick={() => update([...DEFAULT_HIDDEN_COLUMNS])}
          >
            恢复默认列
          </Button>
        </Space>
      }
    >
      <Button size="small">自定义列</Button>
    </Popover>
  );
  return {
    settings,
    visibleColumns: columns.filter(
      (c) => c.key === 'title' || !hidden.includes(String(c.key)),
    ),
  };
}
