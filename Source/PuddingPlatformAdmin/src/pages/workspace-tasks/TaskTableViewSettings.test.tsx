import * as React from 'react';
import { fireEvent, render, screen } from '@testing-library/react';
import { compareTaskDates, useTaskTableView } from './TaskTableViewSettings';

function Example() {
  const { visibleColumns, settings } = useTaskTableView([{key:'title', title:'标题'},{key:'priority',title:'优先级'}]);
  return <>{settings}<output>{visibleColumns.map(c => c.key).join(',')}</output></>;
}

test('取消列会保留标题，重开后仍可恢复默认列', async () => {
  const values = new Map<string,string>();
  const original = Object.getOwnPropertyDescriptor(window, 'localStorage');
  Object.defineProperty(window,'localStorage',{ configurable:true, value:{
    getItem:(key:string)=>values.get(key) ?? null, setItem:(key:string,value:string)=>values.set(key,value),
  }});
  try {
    const first = render(<Example/>);
    fireEvent.click(screen.getByRole('button',{name:'自定义列'}));
    fireEvent.click(await screen.findByRole('checkbox',{name:'优先级'}));
    expect(screen.getByRole('status').textContent).toBe('title');
    first.unmount();
    render(<Example/>);
    expect(screen.getByRole('status').textContent).toBe('title');
    fireEvent.click(screen.getByRole('button',{name:'自定义列'}));
    fireEvent.click(await screen.findByRole('button',{name:'恢复默认列'}));
    expect(screen.getByRole('status').textContent).toBe('title,priority');
  } finally {
    if (original) Object.defineProperty(window,'localStorage',original);
  }
});

test('按真实时间排序，空日期和无效日期排在有效日期之后', () => {
  expect(compareTaskDates('2026-01-01T08:00:00+08:00','2026-01-01T01:00:00Z')).toBeLessThan(0);
  expect(compareTaskDates(undefined,'2026-01-01')).toBeGreaterThan(0);
  expect(compareTaskDates('invalid',undefined)).toBe(0);
});
