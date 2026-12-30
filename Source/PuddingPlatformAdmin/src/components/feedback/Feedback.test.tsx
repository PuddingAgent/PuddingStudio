import '@ant-design/v5-patch-for-react-19';
import { renderTaskView as render } from '../../../tests/renderTaskView';
import { fireEvent, screen, waitFor, within } from '@testing-library/react';
import { request } from '@umijs/max';
import * as React from 'react';
type TaskDto = import('@/contracts/tasks').TaskDto;
import FeedbackList from './FeedbackList';
import FeedbackModal, { feedbackRequest } from './FeedbackModal';

jest.mock('@umijs/max', () => ({ request: jest.fn() }));
jest.mock('@/services/artifactsApi', () => ({
  loadFeedbackTargets: async () => [{ foundInReleaseId: 'r1', label: '新版 1.2' }],
}));

const api = request as jest.Mock;
const issue = {
  taskId: 'task/1', workspaceId: 'project x', title: '登录白屏', displayKey: '#123',
  status: 'Backlog', workItemKind: 'issue', triageState: 'pending_triage', version: 4,
  updatedAtUtc: '2026-12-30T10:00:00Z',
} as TaskDto;
const defect: TaskDto = { ...issue, status: 'NeedsReview', workItemKind: 'defect', triageState: 'accepted' };
const target = { foundInReleaseId: 'r2', foundInArtifactId: 'a2', commitSha: 'b01646a', label: '测试版' };
const data = { title: ' 白屏 ', description: '切换项目', kind: 'bug', severity: 'major', target } as const;
const shared = { workspaceId: issue.workspaceId, onRefresh: jest.fn() };
const image = new File(['screenshot'], 'screen.png', { type: 'image/png' });
const submitDecision = async () => fireEvent.click(await screen.findByText('确认提交'));

beforeEach(() => {
  api.mockReset();
  shared.onRefresh.mockClear();
});

it('普通反馈只能建问题，QA 可以建缺陷，均保留版本上下文且不提交派发参数', () => {
  for (const role of ['reporter', 'qa'] as const) {
    const payload = feedbackRequest(role, data, 'request1');
    expect(payload).toEqual({
      title: '白屏', clientRequestId: 'request1', workItemKind: role === 'qa' ? 'defect' : 'issue',
      ...(role === 'qa' && { defectSeverity: 'major' }),
      description: expect.stringContaining('S2 一般'),
      foundInReleaseId: 'r2', foundInArtifactId: 'a2', commitSha: 'b01646a',
    });
  }
  expect(feedbackRequest('qa', { ...data, kind: 'suggestion' }, 'request2').workItemKind).toBe('issue');
});

it('查看者看不到提单、分诊和复测按钮，QA 不能给问题立项', () => {
  const { rerender } = render(<FeedbackModal {...shared} workspaceRole="viewer" onClose={jest.fn()} onSuccess={jest.fn()} />);
  expect(screen.queryByText('提交反馈 / Bug')).toBeNull();
  rerender(<FeedbackList {...shared} workspaceRole="viewer" mode="issues" tasks={[issue, defect]} />);
  expect(screen.queryByText('确认立项')).toBeNull();
  expect(screen.queryByText('复测通过')).toBeNull();
  rerender(<FeedbackList {...shared} workspaceRole="qa" mode="triage" tasks={[issue]} />);
  expect(screen.queryByText('确认立项')).toBeNull();
  rerender(<FeedbackList {...shared} workspaceRole="qa" mode="review" tasks={[{ ...defect, status: 'Completed' }]} />);
  expect(screen.queryByText('复测通过')).toBeNull();
});

it('从反馈详情立项时共用抽屉遮罩，取消后保留详情', async () => {
  api.mockResolvedValue({ items: [] });
  render(<FeedbackList {...shared} workspaceRole="developer" mode="triage" tasks={[issue]} />);
  fireEvent.click(screen.getByText('查看详情'));
  const detail = await screen.findByRole('dialog');
  fireEvent.click(within(detail).getByText('确认立项'));
  await screen.findByText('确认提交');
  expect(document.querySelectorAll('.ant-modal-mask, .ant-drawer-mask')).toHaveLength(1);
  fireEvent.click(screen.getByText(/取\s*消/));
  await waitFor(() => expect(screen.queryByText('确认提交')).toBeNull());
  expect(screen.getByRole('dialog')).toBe(detail);
});

it('开发者确认立项时通过分诊接口选择缺陷或需求', async () => {
  api.mockResolvedValue({});
  render(<FeedbackList {...shared} workspaceRole="developer" mode="triage" tasks={[issue]} />);
  fireEvent.click(screen.getByText('确认立项'));
  fireEvent.click(await screen.findByText('转为需求'));
  await submitDecision();
  await waitFor(() => expect(shared.onRefresh).toHaveBeenCalledTimes(1));
  expect(api).toHaveBeenCalledWith('/api/workspaces/project%20x/tasks/task%2F1/triage', expect.objectContaining({
    method: 'POST', data: { action: 'accept', targetKind: 'requirement', expectedVersion: 4 },
  }));
});

it.each([[/追\s*问/, 'need_info'], [/暂不处理/, 'reject']] as const)('主管分诊 %s 时附上说明', async (label, action) => {
  api.mockResolvedValue({});
  render(<FeedbackList {...shared} workspaceRole="manager" mode="triage" tasks={[issue]} />);
  fireEvent.click(screen.getByText(label));
  fireEvent.change(await screen.findByRole('textbox'), { target: { value: ' 需要录屏 ' } });
  await submitDecision();
  await waitFor(() => expect(api).toHaveBeenCalledTimes(1));
  expect(api.mock.calls[0][1].data).toEqual({ action, expectedVersion: 4, reason: '需要录屏' });
});

it('复测通过可指定修复版本', async () => {
  api.mockResolvedValue({});
  render(<FeedbackList {...shared} workspaceRole="qa" mode="review" tasks={[defect]} />);
  fireEvent.click(screen.getByText('复测通过'));
  fireEvent.mouseDown(await screen.findByRole('combobox'));
  fireEvent.click(await screen.findByText('新版 1.2'));
  await submitDecision();
  await waitFor(() => expect(shared.onRefresh).toHaveBeenCalledTimes(1));
  expect(api.mock.calls[0][1].data).toEqual({ decision: 'passed', fixedInReleaseId: 'r1', expectedVersion: 4 });
});

it('复测打回拒绝空白说明，支持粘贴截图到单据讨论', async () => {
  api.mockResolvedValue({});
  render(<FeedbackList {...shared} workspaceRole="qa" mode="review" tasks={[defect]} />);
  fireEvent.click(screen.getByText(/打\s*回/));
  const input = await screen.findByRole('textbox');
  fireEvent.change(input, { target: { value: '   ' } });
  await submitDecision();
  expect(await screen.findByText('请填写说明后再提交')).toBeTruthy();
  expect(api).not.toHaveBeenCalled();
  fireEvent.change(input, { target: { value: ' 仍然白屏 ' } });
  fireEvent.paste(input, { clipboardData: { files: [image] } });
  await submitDecision();
  await waitFor(() => expect(shared.onRefresh).toHaveBeenCalledTimes(1));
  expect(api).toHaveBeenCalledWith('/api/workspaces/project%20x/tasks/task%2F1/qa-verify', expect.objectContaining({
    method: 'POST', data: { decision: 'rejected', reason: '仍然白屏', expectedVersion: 4 },
  }));
  expect(api.mock.calls[1][0]).toContain('/task%2F1/discussion');
  expect(api.mock.calls[1][1].data.get('file').name).toBe('screen.png');
});

it('版本预填反馈提交成功、附图失败时只重试上传', async () => {
  const onSuccess = jest.fn();
  api.mockResolvedValueOnce(issue).mockRejectedValueOnce(new Error('offline')).mockResolvedValue({});
  render(<FeedbackModal {...shared} workspaceRole="reporter" target={target} onClose={jest.fn()} onSuccess={onSuccess} />);
  fireEvent.change(screen.getByPlaceholderText('简要概括问题或建议'), { target: { value: '登录失败' } });
  const description = screen.getByPlaceholderText(/操作步骤/);
  fireEvent.change(description, { target: { value: '点击登录' } });
  fireEvent.paste(description, { clipboardData: { files: [image] } });
  fireEvent.click(screen.getByText('提交反馈'));
  fireEvent.click(await screen.findByText('重试上传'));
  await waitFor(() => expect(onSuccess).toHaveBeenCalledTimes(1));
  expect(api.mock.calls.map(([url]) => url)).toEqual([
    '/api/workspaces/project%20x/tasks',
    '/api/workspaces/project%20x/tasks/task%2F1/discussion',
    '/api/workspaces/project%20x/tasks/task%2F1/discussion',
  ]);
  expect(api.mock.calls[0][1].data).toMatchObject({
    foundInReleaseId: 'r2', foundInArtifactId: 'a2', commitSha: 'b01646a',
  });
});

it('反馈者可以在追问下补充信息，留言不会邀请智能体或提交交付物', async () => {
  api.mockResolvedValueOnce({ items: [] }).mockResolvedValueOnce({
    sequence: 1, commentId: 'p1', content: '手机横屏复现', createdAtUtc: issue.updatedAtUtc,
  });
  render(<FeedbackList {...shared} workspaceRole="reporter" mode="issues" tasks={[{ ...issue, triageState: 'need_info' }]} />);
  fireEvent.click(screen.getByText('查看详情'));
  fireEvent.change(await screen.findByPlaceholderText('补充问题细节或回复追问'), { target: { value: '手机横屏复现' } });
  fireEvent.click(screen.getByText('发送补充信息'));
  expect(await screen.findByText('手机横屏复现')).toBeTruthy();
  const [path, options] = api.mock.calls[1];
  expect(path).toBe('/api/workspaces/project%20x/tasks/task%2F1/discussion');
  expect(options.data.get('content')).toBe('手机横屏复现');
  expect(options.data.has('mention')).toBe(false);
  expect(options.data.has('deliverable')).toBe(false);
});
