import * as React from 'react';
import { App } from 'antd';
import { screen, render, fireEvent, waitFor } from '@testing-library/react';
import { request } from '@umijs/max';
import { DispatchSettings } from './DispatchSettings';
import { defaultStep, stageKeys } from '@/components/tasks/stageShared';
jest.mock('@umijs/max', () => ({ request: jest.fn() }));
const req = request as jest.Mock;
function mount(readOnly = false) {
  req.mockReset().mockImplementation(async (url: string) => {
    if (url.endsWith('/dispatch-policy-templates'))
      return {
        items: [
          {
            templateId: 'std',
            name: '标准研发',
            isSystem: true,
            version: 3,
            steps: stageKeys.map(defaultStep),
          },
        ],
      };
    if (url.endsWith('/dispatch-throttling'))
      return {
        revision: 8,
        enabled: true,
        autoResearchBacklogEnabled: true,
        maxConcurrentResearch: 2,
        maxConcurrentPlan: 2,
        maxConcurrentImplement: 3,
        maxConcurrentVerify: 4,
        activeCounts: { research: 1, plan: 0, implement: 2, verify: 0 },
      };
    return { items: [] };
  });
  render(
    <App>
      <DispatchSettings
        workspace="ws"
        readOnly={readOnly}
        revision={0}
        agents={[]}
        onClose={jest.fn()}
      />
    </App>,
  );
}
function posted(method: string) {
  return req.mock.calls.find(([, opts]) => opts.method === method)?.[1].data;
}
it('clones a system template as a new six-step policy with push disabled', async () => {
  mount();
  await screen.findByText('标准研发');
  expect(screen.queryByRole('button', { name: /删\s*除/ })).toBeNull();
  fireEvent.click(screen.getByRole('button', { name: /克\s*隆/ }));
  await screen.findByText(/禁止将 flash/);
  fireEvent.click(screen.getByText('6 · 归档'));
  expect(
    screen.getByLabelText('归档时自动推送').getAttribute('aria-checked'),
  ).toBe('false');
  fireEvent.click(screen.getByRole('button', { name: /保\s*存/ }));
  await waitFor(() => expect(posted('POST')?.steps).toHaveLength(6));
  expect(posted('POST').steps[2]).toMatchObject({
    allowedTiers: ['coding_cli'],
    excludedModelPatterns: ['*flash*'],
  });
  expect(posted('POST').steps[5].autoPush).toBe(false);
  expect(posted('POST').templateId).toBeUndefined();
}, 15000);
it('adds and removes mandatory custom checks and saves the instructions', async () => {
  mount();
  fireEvent.click(await screen.findByText('自定义验收规则包'));
  fireEvent.click(await screen.findByText('新建规则包'));
  fireEvent.change(await screen.findByLabelText('规则包名称'), {
    target: { value: '文档检查' },
  });
  fireEvent.change(screen.getByLabelText('验证提示词'), {
    target: { value: '验证链接' },
  });
  fireEvent.click(screen.getByText('添加检查项'));
  fireEvent.click(screen.getByRole('button', { name: /移\s*除/ }));
  fireEvent.click(screen.getByText('添加检查项'));
  fireEvent.change(screen.getByLabelText('编号'), {
    target: { value: 'doc.link' },
  });
  fireEvent.change(screen.getByLabelText('检查内容'), {
    target: { value: '链接可用' },
  });
  fireEvent.click(screen.getByRole('button', { name: /保\s*存/ }));
  await waitFor(() =>
    expect(posted('POST')).toMatchObject({
      name: '文档检查',
      scope: 'workspace',
      promptInstructions: '验证链接',
      checklistItems: [{ code: 'doc.link', required: true, title: '链接可用' }],
    }),
  );
}, 10000);
it('submits a revision guarded limit, never submitting live counters', async () => {
  mount();
  fireEvent.click(await screen.findByText('自动调度节流设置'));
  expect(await screen.findByText('进行中 2')).toBeTruthy();
  fireEvent.change(screen.getByLabelText('规划并发上限'), {
    target: { value: '0' },
  });
  fireEvent.click(screen.getByLabelText('自动调研积压任务'));
  fireEvent.click(screen.getByText('保存调度设置'));
  await waitFor(() =>
    expect(posted('PUT')).toMatchObject({
      expectedRevision: 8,
      maxConcurrentPlan: 0,
      maxConcurrentPerCliAgent: 1,
      autoResearchBacklogEnabled: false,
    }),
  );
  expect(posted('PUT')).not.toHaveProperty('activeCounts');
});
it('protects read-only settings', async () => {
  mount(true);
  await screen.findByText('标准研发');
  expect(screen.getByText('新建模板').closest('button')?.disabled).toBe(true);
  fireEvent.click(screen.getByText('自动调度节流设置'));
  expect(
    (await screen.findByText('保存调度设置')).closest('button')?.disabled,
  ).toBe(true);
});
