import {
  act,
  fireEvent,
  render,
  screen,
  waitFor,
} from '@testing-library/react';
import React from 'react';
import { getCompactionSnapshot } from '@/services/domains/sessions/compactionSnapshot';
import CompactionLogDrawer from './CompactionLogDrawer';

type CompactionSnapshotStage =
  import('@/services/domains/sessions/compactionSnapshot').CompactionSnapshotStage;

jest.mock('@/services/domains/sessions/compactionSnapshot', () => ({
  getCompactionSnapshot: jest.fn(),
}));

const read = jest.mocked(getCompactionSnapshot);
const stage = (kind: string, detail: CompactionSnapshotStage['detail']) => ({
  kind,
  atUtc: '2026-12-31T00:00:00Z',
  detail,
});
const openLog = () =>
  render(
    React.createElement(CompactionLogDrawer, {
      workspaceId: 'ws',
      sessionId: 'old',
      compactionId: 'example',
      onClose: jest.fn(),
    }),
  );

beforeEach(() => {
  read.mockReset();
});

it('shows the original, both summaries and ordered input with tool changes', async () => {
  read.mockResolvedValueOnce([
    stage('started', { tools: ['oldTool', 'keep'] }),
    stage('summary_input', {
      messages: [
        { role: 'user', content: '<img src="https://example.invalid/">' },
      ],
    }),
    stage('generated', { summary: '候选内容' }),
    stage('applying', { tools: ['keep', 'newTool'] }),
    stage('outcome', {
      applied: true,
      summaryMarkdown: '写入内容',
      beforeTokens: 800,
      afterTokens: 100,
    }),
    stage('handoff', { nextSessionId: 'next' }),
    stage('first_input', {
      nextSessionId: 'next',
      messages: [
        { role: 'System', content: '系统正文' },
        {
          role: 'Assistant',
          providerRole: 'User',
          isContextSummary: true,
          content: '摘要正文',
        },
        {
          role: 'Tool',
          content: '工具结果',
          toolName: 'lookup',
          toolCallId: 'call-3',
        },
      ],
      tools: [{ name: 'newTool', parameters: { required: ['x'] } }],
    }),
  ]);
  openLog();
  expect(await screen.findByText('候选内容')).toBeTruthy();
  expect(read).toHaveBeenCalledWith(
    'ws',
    'old',
    'example',
    expect.any(AbortSignal),
  );
  expect(screen.getByText(/未脱敏/)).toBeTruthy();
  expect(screen.getByText(/<img src=/).querySelector('img')).toBeNull();
  expect(screen.getByText('写入内容')).toBeTruthy();
  expect(screen.getByText('压缩后 100 Token')).toBeTruthy();
  expect(screen.getByText(/old → 后续会话 · next/)).toBeTruthy();
  expect(screen.getByText('新增 · newTool')).toBeTruthy();
  expect(screen.getByText('移除 · oldTool')).toBeTruthy();
  expect(screen.getByText('1 · 系统')).toBeTruthy();
  expect(screen.getByText('2 · 用户')).toBeTruthy();
  expect(screen.getByText('摘要正文')).toBeTruthy();
  const info = screen.getByText('工具与调用编号');
  expect(info.closest('details')?.open).toBe(false);
  fireEvent.click(info);
  expect(screen.getByText('lookup call-3')).toBeTruthy();
  fireEvent.click(screen.getByText('工具定义（1）'));
  fireEvent.click(screen.getByText('newTool'));
  expect(await screen.findByText(/"required"/)).toBeTruthy();
});

it('does not treat a candidate as a saved summary and explains missing input', async () => {
  read.mockResolvedValueOnce([
    stage('generated', { summary: '只生成了候选内容' }),
    stage('outcome', { applied: false, reason: 'summary_over_budget' }),
    stage('capture_limit', { omittedKind: 'first_input' }),
  ]);
  openLog();
  expect(await screen.findByText('只生成了候选内容')).toBeTruthy();
  expect(screen.getByText(/摘要仍然过长/)).toBeTruthy();
  expect(screen.getByText('本次没有替换上下文。')).toBeTruthy();
  expect(screen.getByText(/快照达到大小上限/)).toBeTruthy();
});

it('keeps an in-place request and a long body readable without putting the entire record in the DOM', async () => {
  read.mockResolvedValueOnce([
    stage('outcome', { applied: true, summaryMarkdown: '摘要' }),
    stage('first_input', {
      nextSessionId: 'old',
      messages: [{ role: 'User', content: '内容'.repeat(9000) + '末尾' }],
    }),
  ]);
  openLog();
  expect(await screen.findByText(/在本会话继续/)).toBeTruthy();
  expect(screen.queryByText(/末尾/)).toBeNull();
  fireEvent.click(screen.getByText('展开完整原文'));
  expect(screen.getByText(/末尾/)).toBeTruthy();
});

it('handles missing, denied and retry without exposing server errors', async () => {
  read
    .mockResolvedValueOnce([])
    .mockRejectedValueOnce({ response: { status: 403, data: 'private path' } })
    .mockResolvedValueOnce([
      stage('handoff_failed', { phase: 'session_handoff' }),
    ]);
  openLog();
  expect(await screen.findByText(/暂无压缩日志/)).toBeTruthy();
  fireEvent.click(screen.getByRole('button', { name: '重新读取' }));
  expect(await screen.findByText(/无法访问这份日志/)).toBeTruthy();
  expect(screen.queryByText(/private path/)).toBeNull();
  fireEvent.click(screen.getByRole('button', { name: /重\s*试/ }));
  expect(await screen.findByText(/未能切换到新会话/)).toBeTruthy();
});

it('aborts pending requests and ignores late responses after close', async () => {
  let finish!: (stages: CompactionSnapshotStage[]) => void;
  read.mockImplementationOnce(
    () =>
      new Promise((resolve) => {
        finish = resolve;
      }),
  );
  const { unmount } = openLog();
  await waitFor(() => expect(read).toHaveBeenCalled());
  expect(screen.getByLabelText('正在读取压缩日志')).toBeTruthy();
  unmount();
  expect(read.mock.calls[0][3].aborted).toBe(true);
  await act(async () => finish([stage('generated', { summary: '过期原文' })]));
  expect(screen.queryByText('过期原文')).toBeNull();
  expect(screen.queryByRole('dialog')).toBeNull();
});
