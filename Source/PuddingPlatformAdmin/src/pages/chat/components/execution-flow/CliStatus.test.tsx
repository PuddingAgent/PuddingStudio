import { render, screen } from '@testing-library/react';
import React from 'react';
import { CliStatus, cliStage } from './CliStatus';
import { buildTurnStatsParts } from './TurnStatsLine';
import type { TimelineItem } from '../../types';

const base = { driver: 'codex', startedAt: 100, answering: false };
function item(id: string, type: TimelineItem['type'], timestamp: number, name?: string): TimelineItem {
  return { id, toolCallId: id, type, timestamp, name, collapsed: false };
}

it('switches from connecting to parallel calls, result processing and answer', () => {
  const { rerender } = render(<CliStatus {...base} />);
  const status = () => screen.getByTestId('cli-status').textContent;
  expect(status()).toContain('Codex · 正在连接');
  const items = [item('1','tool_call',200,'shell'), item('2','tool_call',300,'apply_patch')];
  rerender(<CliStatus {...base} items={items} />);
  expect(status()).toContain('正在执行 apply_patch 等 2 项');
  items.push(item('2','tool_result',400));
  expect(cliStage({...base,items})).toMatchObject({ label:'正在执行 shell',since:200 });
  items.push({...item('1','tool_result',500),exitCode:3});
  expect(cliStage({...base,items}).label).toContain('工具失败');
  rerender(<CliStatus {...base} items={items} answering />);
  expect(status()).toContain('正在生成回复');
  expect(buildTurnStatsParts({ providerId:'cli:codex', providerTtftMs:312, toolCount:2 }))
    .toEqual(expect.arrayContaining(['首次响应 312 ms','工具 2 次']));
});

it('shows the DSH phase and ignores the initial connection marker', () => {
  const items = [{...item('3','thinking',120),text:'CLI · DSH · 正在连接\n'}];
  expect(cliStage({...base,items}).phase).toBe('connecting');
  items.push({...item('4','thinking',180),text:'第 3 步 · 开始执行\n'});
  expect(cliStage({...base,items})).toMatchObject({ phase:'reasoning',label:'第 3 步 · 开始执行' });
});
