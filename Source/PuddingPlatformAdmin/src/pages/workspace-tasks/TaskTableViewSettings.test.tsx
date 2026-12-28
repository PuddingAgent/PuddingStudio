import * as React from 'react';
import { fireEvent, render, screen } from '@testing-library/react';
import {
  compareTaskDates,
  DEFAULT_HIDDEN_COLUMNS,
  useTaskTableView,
} from './TaskTableViewSettings';
import { useTaskSortPreference } from '@/components/tasks/taskSort';

function Example() {
  const { visibleColumns, settings } = useTaskTableView([
    { key: 'displayKey', title: '编号' },
    { key: 'title', title: '标题' },
    { key: 'wave', title: '波次' },
    { key: 'dependencies', title: '依赖状态' },
    { key: 'parallelGroup', title: '并行组' },
    { key: 'status', title: '原始状态' },
    { key: 'priority', title: '优先级' },
  ]);
  return <>{settings}<output>{visibleColumns.map(c => c.key).join(',')}</output></>;
}

function SortExample({ ws }: { ws: string }) {
  const [mode, setMode] = useTaskSortPreference(ws);
  return (
    <div>
      <span data-testid="sort-mode">{mode}</span>
      <button type="button" onClick={() => setMode('number_asc')}>切正序</button>
    </div>
  );
}

test('默认隐藏波次/依赖/并行组/原始状态且不受旧键污染，勾回和恢复默认均生效', async () => {
  const values = new Map<string, string>([
    ['pudding.taskTable.hiddenColumns', '["status"]'],
  ]);
  const original = Object.getOwnPropertyDescriptor(window, 'localStorage');
  Object.defineProperty(window, 'localStorage', { configurable: true, value: {
    getItem: (key: string) => values.get(key) ?? null,
    setItem: (key: string, value: string) => values.set(key, value),
  } });
  try {
    expect(DEFAULT_HIDDEN_COLUMNS).toEqual(expect.arrayContaining(['status', 'wave', 'dependencies', 'parallelGroup']));
    const first = render(<Example />);
    expect(screen.getByRole('status').textContent).toBe('displayKey,title,priority');
    fireEvent.click(screen.getByRole('button', { name: '自定义列' }));
    fireEvent.click(await screen.findByRole('checkbox', { name: '波次' }));
    expect(screen.getByRole('status').textContent).toBe('displayKey,title,wave,priority');
    fireEvent.click(screen.getByRole('checkbox', { name: '优先级' }));
    expect(screen.getByRole('status').textContent).toBe('displayKey,title,wave');
    first.unmount();
    render(<Example />);
    expect(screen.getByRole('status').textContent).toBe('displayKey,title,wave');
    fireEvent.click(screen.getByRole('button', { name: '自定义列' }));
    fireEvent.click(await screen.findByRole('button', { name: '恢复默认列' }));
    expect(screen.getByRole('status').textContent).toBe('displayKey,title,priority');
  } finally {
    if (original) Object.defineProperty(window, 'localStorage', original);
  }
});

test('排序偏好按工作区持久化，默认编号倒序', () => {
  localStorage.clear();
  const first = render(<SortExample ws="ws-a" />);
  expect(screen.getByTestId('sort-mode').textContent).toBe('number_desc');
  fireEvent.click(screen.getByText('切正序'));
  expect(screen.getByTestId('sort-mode').textContent).toBe('number_asc');
  first.unmount();

  const second = render(<SortExample ws="ws-a" />);
  expect(screen.getByTestId('sort-mode').textContent).toBe('number_asc');
  second.unmount();

  render(<SortExample ws="ws-b" />);
  expect(screen.getByTestId('sort-mode').textContent).toBe('number_desc');
});

test('按真实时间排序，空日期和无效日期排在有效日期之后', () => {
  expect(compareTaskDates('2026-01-01T08:00:00+08:00', '2026-01-01T01:00:00Z')).toBeLessThan(0);
  expect(compareTaskDates(undefined, '2026-01-01')).toBeGreaterThan(0);
  expect(compareTaskDates('invalid', undefined)).toBe(0);
});
