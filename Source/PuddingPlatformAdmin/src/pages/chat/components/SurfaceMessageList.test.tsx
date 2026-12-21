import * as React from 'react';
import { UiSubmissionProvider } from '../uiSubmission/UiSubmissionContext';
import { CompactionRetryContext } from './CompactionCard';
import { render, screen, fireEvent, act, within } from '@testing-library/react';
import { EmbeddedChatSurface } from '../surface/EmbeddedChatSurface';
import { fixture, main, task, opened, turn } from '../surface/testing/fixture';
import { SurfaceMessageList } from './SurfaceMessageList';

jest.mock('../styles', () => ({
  useChatStyles: () => ({
    styles: new Proxy({}, { get: (_, prop) => String(prop) }),
  }),
}));
jest.mock('./MessageRow', () => {
  const { useUiSubmission } = jest.requireActual(
    '../uiSubmission/UiSubmissionContext',
  );
  const { CompactionRetryContext } = jest.requireActual('./CompactionCard');
  const React = jest.requireActual('react');
  return function Row() {
    const forms = useUiSubmission();
    const retry = React.useContext(CompactionRetryContext);
    return (
      <>
        {forms && (
          <button
            onClick={() => forms.submit({ kind: 'survey', panelId: 'poll' })}
          >
            回填
          </button>
        )}
        {retry && <button onClick={retry}>压缩重试</button>}
      </>
    );
  };
});

it('keeps one viewport per window and binds real approval and plan cards only in the writable window', async () => {
  const { client, runtime } = fixture();
  const row = turn('one');
  row.assistant.approvalCard = {
    approvalId: 'approval',
    toolName: '工具',
    description: '需要批准',
    status: 'pending',
    requestedAt: '2026-12-20',
    riskLevel: 'low',
  };
  row.assistant.planCard = {
    planId: 'plan',
    status: 'pending',
    steps: [{ id: 's', title: '步骤一' }],
    requestedAt: '2026-12-20',
  };
  client.ensureScoped.mockImplementation(async (target) =>
    opened(target, [row]),
  );
  render(
    <>
      <EmbeddedChatSurface
        runtime={runtime}
        binding={main}
        MessageList={SurfaceMessageList}
        label="常驻"
        variant="full"
      />
      <EmbeddedChatSurface
        runtime={runtime}
        binding={{ ...task, readOnly: true }}
        MessageList={SurfaceMessageList}
        label="任务"
        variant="modal"
      />
    </>,
  );
  await act(async () => {});
  const locked = within(screen.getByRole('region', { name: '任务' }));
  const writable = within(screen.getByRole('region', { name: '常驻' }));
  for (const panel of [writable, locked]) {
    expect(panel.getAllByTestId('chat-message-viewport-content')).toHaveLength(
      1,
    );
    expect(panel.getByTestId('approval-card')).toBeTruthy();
    expect(panel.getByTestId('editable-plan-card')).toBeTruthy();
  }
  expect(locked.queryByTestId('approval-card-allow-once')).toBeNull();
  expect(locked.queryByTestId('plan-card-actions')).toBeNull();
  expect(locked.queryByTestId('plan-step-delete-0')).toBeNull();
  expect(
    (locked.getByTestId('plan-step-title-0') as HTMLInputElement).disabled,
  ).toBe(true);
  expect(client.command).not.toHaveBeenCalled();
  fireEvent.click(writable.getByTestId('approval-card-allow-once'));
  fireEvent.click(writable.getByTestId('plan-card-approve-build'));
  await act(async () => {});
  expect(
    client.command.mock.calls.map(([id, command]) => [id, command]),
  ).toEqual([
    [
      'main',
      {
        kind: 'approval',
        request: { approvalId: 'approval', decision: 'allow_once' },
      },
    ],
    [
      'main',
      {
        kind: 'plan',
        request: {
          planId: 'plan',
          decision: 'approve_and_build',
          steps: row.assistant.planCard.steps,
        },
      },
    ],
  ]);
});

it('isolates form submissions, full text and compaction from an enclosing host', async () => {
  const { client, runtime } = fixture();
  const parent = jest.fn();
  const expand = jest.fn();
  const retry = jest.fn();
  const row = turn('one');
  row.userMessage.expandMessageId = 'long';
  client.ensureScoped.mockImplementation(async (target) =>
    opened(target, [row]),
  );
  render(
    <UiSubmissionProvider onSubmit={parent}>
      <CompactionRetryContext.Provider value={parent}>
        <EmbeddedChatSurface
          runtime={runtime}
          binding={{ ...main, readOnly: true }}
          label="常驻"
          variant="embedded"
          MessageList={SurfaceMessageList}
        />
        <EmbeddedChatSurface
          runtime={runtime}
          binding={task}
          label="任务"
          variant="drawer"
          MessageList={(props) => (
            <SurfaceMessageList
              {...props}
              retryCompaction={retry}
              expandMessage={expand}
            />
          )}
        />
      </CompactionRetryContext.Provider>
    </UiSubmissionProvider>,
  );
  await act(async () => {});
  const locked = within(screen.getByRole('region', { name: '常驻' }));
  const writable = within(screen.getByRole('region', { name: '任务' }));
  expect(locked.queryByText('回填')).toBeNull();
  expect(locked.queryByText('压缩重试')).toBeNull();
  expect(locked.queryByText('展开全文')).toBeNull();
  fireEvent.click(writable.getAllByText('回填')[0]);
  expect(
    (writable.getByRole('textbox') as HTMLTextAreaElement).value,
  ).toContain('UI_SUBMISSION');
  fireEvent.click(writable.getAllByText('压缩重试')[0]);
  fireEvent.click(writable.getByText('展开全文'));
  expect(expand).toHaveBeenCalledWith('task-A', 'long');
  expect(retry).toHaveBeenCalledWith('task-A');
  expect(parent).not.toHaveBeenCalled();
  expect(client.command).not.toHaveBeenCalled();
});

it('inserts suggestions only into the corresponding draft', async () => {
  const { runtime } = fixture();
  render(
    <>
      <EmbeddedChatSurface
        runtime={runtime}
        binding={main}
        label="主窗"
        variant="full"
        MessageList={SurfaceMessageList}
      />
      <EmbeddedChatSurface
        runtime={runtime}
        binding={task}
        label="弹窗"
        variant="modal"
        MessageList={SurfaceMessageList}
      />
    </>,
  );
  await act(async () => {});
  const [first, second] = screen.getAllByRole(
    'textbox',
  ) as HTMLTextAreaElement[];
  fireEvent.change(first, { target: { value: '保留' } });
  fireEvent.click(screen.getAllByText('分析代码')[1]);
  expect(first.value).toBe('保留');
  expect(second.value).toBe('分析代码');
});
