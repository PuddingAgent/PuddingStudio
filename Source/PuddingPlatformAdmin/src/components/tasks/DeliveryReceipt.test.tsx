import * as React from 'react';
import { fireEvent, render, screen } from '@testing-library/react';
import { request } from '@umijs/max';
import { beforeAcceptance, DeliveryReceipt, PinnedReceipt } from './DeliveryReceipt';
type Delivery = import('./taskPosts').Delivery;

jest.mock('@umijs/max', () => ({ request: jest.fn() }));
const data: Delivery = {
  taskId: 't', taskVersion: 2, isComplete: true, snapshotAtUtc: '', canAccept: false, participants: 0,
  requests: [], posts: [], checks: [{ id: 'a', requirement: '交付月报', passed: true, conclusion: '已通过',
    source: '受控检查', evidenceRefs: ['gate://run/checks', 'gate://run/diff-1'] }],
  signature: { reviewerAgentId: 'reviewer', signedAtUtc: '2026-12-20T09:00:00Z', commit: '123456789',
    fileCount: 1, files: ['Report.ts'], reports: [{ executed: 5, passed: 5, tests: ['Report.Validate'] }],
    diff: 'diff --git a/Report.ts b/Report.ts\n@@ -1 +1 @@\n-old\n+new' },
};
it.each([['测试报告', 'Report.Validate'], ['变更片段 1', '+new'], ['小雨 已签字通过', '123456789']])(
  'preview signed evidence %s without changing task', async (label, text) => {
    const { container } = render(<DeliveryReceipt data={data} name={() => '小雨'} />);
    expect(container.textContent).toContain('自动测试通过 5 项');
    expect(container.textContent).toContain('1 个文件 · 新增 1 行，删除 1 行');
    expect(container.textContent).not.toContain('gate://');
    fireEvent.click(screen.getByText(label));
    expect((await screen.findByRole('dialog')).textContent).toContain(text);
    expect(request).not.toHaveBeenCalled();
  });
it('shows the signed line totals without exposing restricted paths or source', () => {
  const signature = { ...data.signature!, files: undefined, diff: undefined, addedLines: 12, removedLines: 0 };
  const { container } = render(<DeliveryReceipt data={{ ...data, signature }} name={() => '小雨'} />);
  expect(container.textContent).toContain('1 个文件 · 新增 12 行，删除 0 行');
  expect(container.textContent).toContain('变更详情仅管理员可见');
  expect(container.textContent).not.toMatch(/Report[.]ts|[+]new/);
  expect(screen.queryByRole('button', { name: /个文件/ })).toBeNull();
});
it('rejects mismatched delivery versions', async () => {
  (request as jest.Mock).mockResolvedValue(data);
  render(<PinnedReceipt task={{taskId: 't', version: 3, status: 'Completed'}} workspace="ws" name={id=>id} />);
  await screen.findByText(/重\s*试/);
  expect(screen.queryByText(/签字通过/)).toBeNull();
});
it('does not infer signature or tests from a passed check', () => {
  const { container } = render(<DeliveryReceipt data={{...data,signature:undefined}} name={id=>id} />);
  expect(container.textContent).toContain('暂无签字记录');
  expect(container.textContent).toContain('尚无自动测试统计');
});

it.each(['service_restart_recovery', 'awaitingHumanInput', 'needs_input'])(
  '无个人请求时按任务暂停原因收起验收提示 %s，保留真正的检查和签收状态', blockerKind => {
    const task = { status: 'Blocked', blockerKind };
    const empty = { ...data, signature: undefined, checks: [] };
    expect(beforeAcceptance(empty, task)).toBe('reply');
    expect(beforeAcceptance({ ...empty, checking: true }, task)).toBeUndefined();
    expect(beforeAcceptance({ ...empty, canAccept: true }, task)).toBeUndefined();
    expect(beforeAcceptance(data, task)).toBeUndefined();
  });

it('等待回复时概述不显示空验收单，实际待验收状态恢复原有报告', () => {
  const empty = { ...data, signature: undefined, checks: [] };
  const reply = { kind: 'reply' as const, reason: '请选择范围', sinceUtc: data.snapshotAtUtc };
  const { rerender } = render(<DeliveryReceipt data={{ ...empty, requests: [reply] }} name={id => id} />);
  expect(screen.queryByRole('region', { name: '交付验收单' })).toBeNull();
  rerender(<DeliveryReceipt data={empty} name={id => id} />);
  expect(screen.getByText('暂无本版检查报告')).toBeTruthy();
});
