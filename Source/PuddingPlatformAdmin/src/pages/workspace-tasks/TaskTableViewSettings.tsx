import * as React from 'react';
import { useState } from 'react';
import { Button, Checkbox, Popover, Space } from 'antd';
import type { ColumnsType } from 'antd/es/table';
import type { TaskDto } from './types';

const storageKey = 'pudding.taskTable.hiddenColumns';

function readHidden(): string[] {
  try {
    const value: unknown = JSON.parse(localStorage.getItem(storageKey) || '["status"]');
    return Array.isArray(value) ? value.filter(v => typeof v === 'string' && v !== 'title') : [];
  } catch { return []; }
}

export function compareTaskDates(left?: string, right?: string) {
  const a = Date.parse(left || ''), b = Date.parse(right || '');
  if (!Number.isFinite(a)) return Number.isFinite(b) ? 1 : 0;
  if (!Number.isFinite(b)) return -1;
  return a - b;
}

export function useTaskTableView(columns: ColumnsType<TaskDto>) {
  const [hidden, setHidden] = useState<string[]>(readHidden);
  function update(keys: string[]) {
    setHidden(keys);
    try { localStorage.setItem(storageKey, JSON.stringify(keys)); } catch { /* Storage can be disabled. */ }
  }
  const settings = <Popover title="显示列" trigger="click" content={
    <Space direction="vertical">
      {columns.filter(c => c.key && c.key !== 'title').map(c => {
        const key = String(c.key);
        return <Checkbox key={key} checked={!hidden.includes(key)} onChange={e =>
          update(e.target.checked ? hidden.filter(id => id !== key) : [...hidden, key])}>{String(c.title)}</Checkbox>;
      })}
      <Button type="link" size="small" onClick={() => update(['status'])}>恢复默认列</Button>
    </Space>
  }><Button size="small">自定义列</Button></Popover>;
  return { settings, visibleColumns: columns.filter(c => c.key === 'title' || !hidden.includes(String(c.key))) };
}
