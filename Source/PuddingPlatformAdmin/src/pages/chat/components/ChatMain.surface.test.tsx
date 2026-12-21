import * as React from 'react';
import { App, ConfigProvider, theme } from 'antd';
import { act, fireEvent, render, screen, within } from '@testing-library/react';
import { useGlobalShortcuts } from '@/hooks/useGlobalShortcuts';
import { decideSessionApproval } from '@/services/platform/api';
import { projectExecutionFlow } from '../projections/executionFlowProjector';
import { EmbeddedChatSurface } from '../surface/EmbeddedChatSurface';
import { fixture, task, turn } from '../surface/testing/fixture';
import { CompactionRetryContext } from './CompactionCard';
import { createChatMainElement } from './chatMainFixture';
import ChatMain from './ChatMain';
import ChatPage from '../index';
import { useLocation } from '@umijs/max';

jest.mock('@umijs/max', () => ({
  history: { push: jest.fn() },
  useModel: () => ({}),
  useLocation: jest.fn(() => ({ search: '' })),
  request: jest.fn(async () => ({})),
}));
jest.mock('@/components', () => ({ WorkspaceNavigationHeader: () => null }));
jest.mock('@/components/GlobalSearch', () => ({
  useSearchScope: () => jest.fn(),
}));
jest.mock('@/services/platform/api', () => ({
  ...jest.requireActual('@/services/platform/api'),
  decideSessionApproval: jest.fn(async () => {}),
}));
jest.mock('../hooks/useNotificationSound', () => ({
  useNotificationSound: () => {},
}));
jest.mock('../hooks/useInitialIdleReady', () => ({
  useInitialIdleReady: () => false,
}));

const originalFetch = global.fetch;
afterEach(() => {
  global.fetch = originalFetch;
  jest.clearAllMocks();
});
function Host({ children }: { children: import('react').ReactNode }) {
  useGlobalShortcuts();
  return <App>{children}</App>;
}

const base = createChatMainElement({ selectedSessionId: 'main' }).props;
const primary = () => screen.getByRole('region', { name: '主聊天' });
const row = () => turn('first');
describe.each(['light', 'dark'])('主会话 %s', (mode) => {
  const retry = jest.fn(async () => {});
  function page(
    props: Partial<
      import('react').ComponentProps<typeof import('./ChatMain').default>
    >,
  ) {
    return (
      <ConfigProvider
        theme={{
          algorithm:
            mode === 'dark' ? theme.darkAlgorithm : theme.defaultAlgorithm,
        }}
      >
        <Host>
          <CompactionRetryContext.Provider value={retry}>
            <ChatMain {...base} {...props} />
          </CompactionRetryContext.Provider>
        </Host>
      </ConfigProvider>
    );
  }

  it('流式更新保留一个视口和输入草稿', async () => {
    const live = row();
    Object.assign(live.assistant, {
      isStreaming: true,
      status: 'streaming',
      answerMarkdown: '片段甲',
    });
    const view = render(
      page({ turns: [live], loading: true, inputValue: '待发草稿' }),
    );
    expect(primary().dataset.variant).toBe('full');
    expect(await within(primary()).findByText('片段甲')).toBeTruthy();
    const viewport = screen.getByTestId('chat-message-viewport-content');
    const final = row();
    final.assistant.answerMarkdown = '片段甲和乙';
    view.rerender(page({ turns: [final], inputValue: '待发草稿' }));
    expect(await within(primary()).findByText('片段甲和乙')).toBeTruthy();
    expect(screen.getByTestId('chat-message-viewport-content')).toBe(viewport);
    expect(
      (screen.getByTestId('chat-input') as HTMLTextAreaElement).value,
    ).toBe('待发草稿');
  });

  it('正文和工具交错，审批只发给常驻会话', async () => {
    const current = row();
    current.assistant.approvalCard = {
      approvalId: 'a',
      toolName: 'read',
      description: '批准读取',
      status: 'pending',
      requestedAt: '2026-12-21',
      riskLevel: 'low',
    };
    current.assistant.answerMarkdown = '工具前工具后';
    const projection = projectExecutionFlow(
      (
        [
          { type: 'message.content.appended', delta: '工具前' },
          {
            type: 'tool.call.requested',
            toolCallId: 'tool',
            name: 'read',
            arguments: '{}',
          },
          {
            type: 'tool.call.completed',
            toolCallId: 'tool',
            name: 'read',
            exitCode: 0,
            output: 'ok',
          },
          { type: 'message.content.appended', delta: '工具后' },
        ] as const
      ).map((e, i) => ({
        ...e,
        eventId: 'event' + i,
        sequence: i + 1,
        occurredAt: '2026-12-21T00:00:00Z',
        runId: 'run',
        turnId: current.turnId,
      })),
    );
    render(page({ turns: [current], getTurnProjection: () => projection }));
    const group = await screen.findByTestId('activity-group-header');
    expect(
      screen.getByText('工具前').compareDocumentPosition(group) &
        Node.DOCUMENT_POSITION_FOLLOWING,
    ).toBeTruthy();
    expect(
      group.compareDocumentPosition(screen.getByText('工具后')) &
        Node.DOCUMENT_POSITION_FOLLOWING,
    ).toBeTruthy();
    await act(async () => {
      fireEvent.click(screen.getByTestId('approval-card-allow-once'));
    });
    expect(decideSessionApproval).toHaveBeenCalledTimes(1);
    expect(decideSessionApproval).toHaveBeenCalledWith('main', {
      approvalId: 'a',
      decision: 'allow_once',
    });
  });

  it('交付物只预览本工作区文档', async () => {
    const current = row();
    current.assistant.answerMarkdown = '[交付报告](file:///D:/demo/report.md)';
    const fetchDocument = jest.fn(async () => ({
      ok: true,
      status: 200,
      json: async () => ({ kind: 'markdown', content: '# 验收结果' }),
    }));
    global.fetch = fetchDocument as unknown as typeof fetch;
    render(page({ turns: [current] }));
    fireEvent.click(await screen.findByRole('button', { name: '交付报告' }));
    expect(
      await screen.findByRole(
        'heading',
        { name: '验收结果' },
        { timeout: 6000 },
      ),
    ).toBeTruthy();
    expect(JSON.stringify(fetchDocument.mock.calls)).toContain('default');
  });

  it('压缩失败可重试', async () => {
    const current = turn('compaction:one');
    current.userMessage.text = '';
    current.assistant.answerMarkdown = '';
    current.assistant.timelineItems = [
      {
        id: 'compact-item',
        type: 'subconscious_step',
        timestamp: 3000,
        collapsed: false,
        compaction: { id: 'one', state: 'failed' },
      },
    ];
    render(page({ turns: [current] }));
    const button = await screen.findByRole('button', { name: '重试' });
    await act(async () => {
      fireEvent.click(button);
    });
    expect(retry).toHaveBeenCalledTimes(1);
  });

  it('历史分页请求一次，旧消息在前', async () => {
    const onLoadMore = jest.fn();
    const view = render(
      page({ turns: [row()], hasMoreMessages: true, onLoadMore }),
    );
    fireEvent.click(await screen.findByText('加载更多历史消息'));
    expect(onLoadMore).toHaveBeenCalledTimes(1);
    const older = turn('earlier');
    older.userMessage.timestamp = 500;
    view.rerender(page({ turns: [older, row()], onLoadMore }));
    expect(primary().textContent).toMatch(/earlier reply.*first reply/);
  });
});

it('全局发送只到聚焦可写窗，切换和关闭任务窗不改变主窗', async () => {
  const { runtime, client } = fixture();
  const send = jest.fn();
  const ui = (id?: string, readOnly = false) => (
    <Host>
      <ChatMain
        {...base}
        turns={[row()]}
        inputValue="主草稿"
        onSendWithMetadata={send}
      />
      {id && (
        <EmbeddedChatSurface
          runtime={runtime}
          binding={{ ...task, scope: 'task', taskId: id, readOnly }}
          label="任务"
          MessageList={() => null}
          variant="modal"
        />
      )}
    </Host>
  );
  const view = render(ui());
  const input = screen.getByTestId('chat-input') as HTMLTextAreaElement;
  const dispatch = async () =>
    act(async () => {
      fireEvent(window, new CustomEvent('pudding:chat:send'));
    });
  view.rerender(ui('A'));
  const popup = await within(
    screen.getByRole('region', { name: '任务' }),
  ).findByRole('textbox');
  fireEvent.change(popup, { target: { value: '任务草稿' } });
  const taskPanel = within(screen.getByRole('region', { name: '任务' }));
  const files = ['one', 'two'].map((name) =>
    new File([name], name + '.png', { type: 'image/png' }),
  );
  fireEvent.change(taskPanel.getByLabelText('添加图片'), { target: { files } });
  const second = taskPanel.getByRole('button', { name: '移除图片 two.png' });
  second.focus();
  fireEvent.click(
    taskPanel.getByRole('button', { name: '移除图片 one.png' }),
  );
  expect(document.activeElement).toBe(second);
  popup.focus();
  await dispatch();
  expect(client.command).toHaveBeenCalledTimes(1);
  expect(client.command.mock.calls[0][0]).toBe('task-A');
  expect(client.command.mock.calls[0][1]).toMatchObject({
    kind: 'send',
    draft: { text: '任务草稿', images: [files[1]] },
  });
  view.rerender(ui('B', true));
  const locked = await screen.findByText('只读会话');
  locked.tabIndex = 0;
  locked.focus();
  await dispatch();
  expect(send).not.toHaveBeenCalled();
  expect(client.command).toHaveBeenCalledTimes(1);
  view.rerender(ui());
  expect(screen.getByTestId('chat-input')).toBe(input);
  expect(input.value).toBe('主草稿');
  act(() => input.focus());
  fireEvent.keyDown(input, { ctrlKey: true, key: 'Enter', isComposing: true });
  expect(send).not.toHaveBeenCalled();
  await dispatch();
  expect(send).toHaveBeenCalledTimes(1);
});

it('rejects task deep links before the main catalog, send queue or stream mount', () => {
  (useLocation as jest.Mock).mockReturnValueOnce({
    search: '?sessionId=TCHAT-foreign',
  });
  render(<ChatPage />);
  expect(screen.getByRole('alert').textContent).toContain('对应任务');
  expect(screen.queryByRole('region', { name: '主聊天' })).toBeNull();
});

it('does not resend a handled, repeating or composing keyboard event', () => {
  const send = jest.fn();
  const consume = jest.fn((e: import('react').KeyboardEvent) =>
    e.preventDefault(),
  );
  render(
    <Host>
      <EmbeddedChatSurface
        variant="full"
        label="main"
        writable
        timeline={null}
        composer={
          <>
            <textarea onKeyDown={consume} />
            <button type="button" data-chat-send="" onClick={send}>
              发送
            </button>
          </>
        }
      />
    </Host>,
  );
  const input = screen.getByRole('textbox');
  input.focus();
  fireEvent.keyDown(input, { key: 'Enter', ctrlKey: true });
  expect(consume).toHaveBeenCalledTimes(1);
  consume.mockImplementation(() => {});
  fireEvent.keyDown(input, { key: 'Enter', ctrlKey: true, repeat: true });
  fireEvent.keyDown(input, { key: 'Enter', ctrlKey: true, isComposing: true });
  expect(send).not.toHaveBeenCalled();
  fireEvent.keyDown(input, { key: 'Enter', ctrlKey: true });
  expect(send).toHaveBeenCalledTimes(1);
  input.blur();
  fireEvent.keyDown(window, { key: 'Enter', ctrlKey: true });
  expect(send).toHaveBeenCalledTimes(1);
});
