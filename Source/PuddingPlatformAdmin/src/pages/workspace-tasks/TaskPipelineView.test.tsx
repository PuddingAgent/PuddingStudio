import { fireEvent, render, screen, waitFor } from '@testing-library/react';
import { App } from 'antd';
import * as React from 'react';
import { TaskPipelineView } from './TaskPipelineView';

const mockListDefinitions = jest.fn();
const mockListRuns = jest.fn();
const mockStart = jest.fn();
const mockGetRun = jest.fn();
const mockSendNodeMessage = jest.fn();
const mockEditHandoff = jest.fn();
const mockUpdateGate = jest.fn();
const mockApproveNode = jest.fn();
const mockEscalateMain = jest.fn();

jest.mock('@/services/taskDagApi', () => ({
  taskDagApi: () => ({ graph: async () => ({ nodes: [{ taskId: 'task-42', displayKey: '#478_02' }] }) }),
}));
jest.mock('@/services/platform/taskResourcesApi', () => ({ getTaskConflicts: jest.fn().mockResolvedValue([]) }));
jest.mock('@/services/platform/pipelineApi', () => ({
  listPipelineDefinitions: (...args: unknown[]) => mockListDefinitions(...args),
  listPipelineRuns: (...args: unknown[]) => mockListRuns(...args),
  getPipelineRun: (...args: unknown[]) => mockGetRun(...args),
  sendPipelineNodeMessage: (...args: unknown[]) => mockSendNodeMessage(...args),
  editPipelineHandoff: (...args: unknown[]) => mockEditHandoff(...args),
  updatePipelineNodeGate: (...args: unknown[]) => mockUpdateGate(...args),
  approvePipelineNode: (...args: unknown[]) => mockApproveNode(...args),
  escalatePipelineNodeToMainAgent: (...args: unknown[]) => mockEscalateMain(...args),
  subscribePipelineRunStream: jest.fn(() => () => {}),
  seedIssueToCommitTemplate: jest.fn(),
  seedMainAgentDirectTemplate: jest.fn(),
  savePipelineDsl: jest.fn(),
  deletePipelineDefinition: jest.fn(),
  convertPipelineDsl: jest.fn(),
  startPipelineRun: (...args: unknown[]) => mockStart(...args),
  stepPipelineRun: jest.fn(),
  pausePipelineRun: jest.fn(),
  resumePipelineRun: jest.fn(),
  cancelPipelineRun: jest.fn(),
  rejectPipelineNode: jest.fn(),
  rollbackPipelineRun: jest.fn(),
  dispatchPipelineEvent: jest.fn(),
  listPipelineTriggers: jest.fn().mockResolvedValue([]),
  upsertPipelineTrigger: jest.fn(),
  deletePipelineTrigger: jest.fn(),
  listPipelineDeliveries: jest.fn().mockResolvedValue([]),
  listCustomEvents: jest.fn().mockResolvedValue([]),
  upsertCustomEvent: jest.fn(),
  deleteCustomEvent: jest.fn(),
  listCustomHooks: jest.fn().mockResolvedValue([]),
  upsertCustomHook: jest.fn(),
  deleteCustomHook: jest.fn(),
}));

const originalRaf = window.requestAnimationFrame;
const originalCancelRaf = window.cancelAnimationFrame;
beforeAll(() => {
  window.requestAnimationFrame = ((cb: FrameRequestCallback) =>
    window.setTimeout(() => cb(Date.now()), 0)) as typeof window.requestAnimationFrame;
  window.cancelAnimationFrame = ((id: number) =>
    window.clearTimeout(id)) as typeof window.cancelAnimationFrame;
});
afterAll(() => {
  window.requestAnimationFrame = originalRaf;
  window.cancelAnimationFrame = originalCancelRaf;
});

function makeRun(): any {
  return {
    runId: 'run-1',
    workspaceId: 'default',
    graphId: 'issue-to-commit',
    revisionId: 'rev-1',
    taskId: 'task-42',
    rootSessionId: 'main-session-1',
    title: 'Issue 自动修复流水线',
    status: 'awaitingHumanInput',
    createdBy: 'admin',
    createdAtUtc: '2026-12-08T08:00:00Z',
    updatedAtUtc: '2026-12-08T08:05:00Z',
    nodes: [
      {
        runId: 'run-1',
        nodeId: 'fix-code',
        title: '代码处理与修复',
        kind: 'subAgent',
        status: 'awaitingHumanInput',
        approvalGateMode: 'auto',
        attempt: 1,
        verificationLoopCount: 1,
        consecutiveNoProgressCount: 0,
        subSessionId: 'pipe:run-1:fix-code',
        effectiveIsolationMode: 'isolatePerNode',
        workingDirectoryPath:
          'D:\\data\\workspaces\\default\\.pipelines\\run-1\\fix-code',
        gitBranchName: 'pudding/pipe-run-1/fix-code',
        lastVerificationDecision: 'needHuman',
        lastVerificationSummary: '子智能体发问等待确认',
        lastQuestionForHuman: '是否需要兼容旧版 API 参数？',
        updatedAtUtc: '2026-12-08T08:02:05Z',
        messages: [
          {
            messageId: 'm1',
            runId: 'run-1',
            nodeId: 'fix-code',
            role: 'assistant',
            authorId: 'subagent:fix-code',
            content: '我定位到了鉴权问题，请问是否需要兼容旧版 API 参数？',
            reasoning: '先确认兼容范围再决定改动方式',
            createdAtUtc: '2026-12-08T08:02:00Z',
          },
          {
            messageId: 'm2',
            runId: 'run-1',
            nodeId: 'fix-code',
            role: 'checker',
            authorId: 'checker',
            content:
              '裁决：需人工回复（NeedHuman）— 子智能体正在等待人工澄清，不得视为完成。',
            createdAtUtc: '2026-12-08T08:02:05Z',
          },
        ],
        verifications: [
          {
            verificationId: 'v1',
            runId: 'run-1',
            nodeId: 'fix-code',
            loopIndex: 1,
            finalDecision: 'needHuman',
            nextNodeStatus: 'awaitingHumanInput',
            reasonCode: 'l2.need_human',
            wasDowngraded: false,
            summary: '等待人类回答兼容性问题',
            questionForHuman: '是否需要兼容旧版 API 参数？',
            createdAtUtc: '2026-12-08T08:02:05Z',
            l1Results: [
              {
                checkId: 'git-diff',
                kind: 'gitDiffNonEmpty',
                required: true,
                passed: false,
                summary: '工作区尚无代码改动',
              },
            ],
          },
        ],
      },
      {
        runId: 'run-1',
        nodeId: 'review',
        title: '代码审查',
        kind: 'subAgent',
        status: 'awaitingHandoffApproval',
        approvalGateMode: 'approveBeforeHandoff',
        attempt: 1,
        verificationLoopCount: 1,
        consecutiveNoProgressCount: 0,
        subSessionId: 'pipe:run-1:review',
        effectiveIsolationMode: 'shareSerialWorktree',
        updatedAtUtc: '2026-12-08T08:04:00Z',
        messages: [],
        verifications: [],
      },
    ],
    handoffs: [
      {
        handoffId: 'ho-1',
        runId: 'run-1',
        fromNodeId: 'review',
        toNodeIds: ['commit'],
        version: 1,
        status: 'awaitingApproval',
        summaryMarkdown: '已完成安全审查，无高危问题。',
        downstreamContextMode: 'append',
        downstreamMessageMarkdown: '请生成规范提交信息',
        diffSummary: '1 file changed',
        l1Passed: true,
        l2Decision: 'handoff',
        loopCount: 1,
        changedFiles: ['Source/Api/Controller.cs'],
        revisions: [],
        updatedAtUtc: '2026-12-08T08:04:00Z',
      },
    ],
    events: [],
  };
}

describe('TaskPipelineView & PipelineNodeMonitorDrawer', () => {
  beforeEach(() => {
    jest.clearAllMocks();
    mockListDefinitions.mockResolvedValue([
      {
        graphId: 'issue-to-commit',
        workspaceId: 'default',
        title: 'Issue 到提交标准流水线',
        objective: 'Issue 到提交闭环',
        currentRevision: 1,
        revisionId: 'rev-1',
        definitionJson: '{}',
        document: {
          schemaVersion: '3.0',
          graphId: 'issue-to-commit',
          workspaceId: 'default',
          title: 'Issue 到提交标准流水线',
          objective: 'Issue 到提交闭环',
          maxConcurrency: 2,
          nodes: [],
          edges: [],
        },
        createdBy: 'admin',
        createdAtUtc: '2026-12-08T08:00:00Z',
        updatedAtUtc: '2026-12-08T08:00:00Z',
      },
    ]);
    mockListRuns.mockResolvedValue([makeRun()]);
  });

  it('聚焦任务和当前运行共用业务编号', async () => {
    render(<App><TaskPipelineView workspaceId="default" focusTaskId="task-42" focusTaskTitle="修复" /></App>);
    expect(await screen.findByText('#478_02 修复')).toBeTruthy();
    expect(await screen.findByText('任务 #478_02')).toBeTruthy();
    expect(document.body.textContent).not.toContain('task-42');
  });

  it('网络重试沿用同一启动编号', async () => {
    const uuid = global.crypto.randomUUID;
    Object.defineProperty(global.crypto, 'randomUUID', {
      configurable: true,
      value: jest.fn().mockReturnValueOnce('first').mockReturnValue('repeat'),
    });
    try {
      mockStart.mockRejectedValueOnce(new Error('连接中断')).mockResolvedValueOnce(makeRun());
      render(<App><TaskPipelineView workspaceId="default" focusTaskId="task-42" /></App>);
      await screen.findByTestId('pipeline-node-fix-code');
      fireEvent.click(screen.getByTestId('pipeline-start-btn'));
      const start = await screen.findByText('创建并启动');
      await waitFor(() => expect(start.closest('button')?.disabled).toBe(false));
      fireEvent.click(start);
      await waitFor(() => expect(mockStart).toHaveBeenCalledTimes(1));
      await screen.findByText('连接中断');
      fireEvent.click(start);
      await waitFor(() => expect(mockStart).toHaveBeenCalledTimes(2));
      expect(mockStart.mock.calls[0][1]).toMatchObject({ taskId: 'task-42', requestId: 'first' });
      expect(mockStart.mock.calls[1]).toEqual(mockStart.mock.calls[0]);
      await screen.findByText('流水线实例已创建');
      mockGetRun.mockResolvedValueOnce(makeRun());
      mockStart.mockRejectedValueOnce({
        response: { data: { code: 'task_owned', ownerKind: 'pipeline', executionId: 'run-1' } },
      });
      fireEvent.click(screen.getByTestId('pipeline-start-btn'));
      const again = await screen.findByText('创建并启动');
      await waitFor(() => expect(again.closest('button')?.disabled).toBe(false));
      fireEvent.click(again);
      await waitFor(() => expect(mockGetRun).toHaveBeenCalledWith('default', 'run-1'));
      expect(mockStart.mock.calls[2][1].requestId).toEqual('repeat');
    } finally {
      Object.defineProperty(global.crypto, 'randomUUID', { configurable: true, value: uuid });
    }
  });

  it('展示流水线节点拓扑、隔离标签、提问提示，并打开节点对话监控抽屉发送回复', async () => {
    const updatedRun = makeRun();
    updatedRun.nodes[0].status = 'ready';
    updatedRun.nodes[0].messages.push({
      messageId: 'm3',
      runId: 'run-1',
      nodeId: 'fix-code',
      role: 'user',
      authorId: 'user',
      content: '不需要兼容旧版，直接替换即可',
      createdAtUtc: '2026-12-08T08:06:00Z',
    });
    mockSendNodeMessage.mockResolvedValue(updatedRun);

    render(
      <App>
        <TaskPipelineView workspaceId="default" />
      </App>,
    );

    expect(await screen.findByTestId('task-pipeline-view')).toBeTruthy();
    expect(screen.getByTestId('pipeline-node-fix-code')).toBeTruthy();
    expect(screen.getByText(/是否需要兼容旧版 API 参数/)).toBeTruthy();
    expect(screen.getByText(/Git Worktree 独立分支/)).toBeTruthy();

    // 打开 chat-demo 风格节点监控与对话抽屉
    fireEvent.click(screen.getByTestId('pipeline-open-node-fix-code'));

    expect(await screen.findByTestId('pipeline-node-chat-stream')).toBeTruthy();
    expect(screen.getByText(/Checker 完成门禁裁决/)).toBeTruthy();

    const input = screen.getByPlaceholderText(/回复该阶段子智能体的提问/);
    fireEvent.change(input, {
      target: { value: '不需要兼容旧版，直接替换即可' },
    });
    fireEvent.click(screen.getByTestId('pipeline-node-send-btn'));

    await waitFor(() => {
      expect(mockSendNodeMessage).toHaveBeenCalledWith(
        'default',
        'run-1',
        'fix-code',
        '不需要兼容旧版，直接替换即可',
        true,
      );
    });
  });

  it('支持在节点抽屉中编辑交接包下游上下文并静默刷新 Run', async () => {
    const refreshed = makeRun();
    refreshed.handoffs[0].version = 2;
    refreshed.handoffs[0].downstreamMessageMarkdown = '请附带回归测试编号';
    mockEditHandoff.mockResolvedValue(refreshed.handoffs[0]);
    mockGetRun.mockResolvedValue(refreshed);

    render(
      <App>
        <TaskPipelineView workspaceId="default" />
      </App>,
    );

    expect(await screen.findByTestId('pipeline-open-node-review')).toBeTruthy();
    fireEvent.click(screen.getByTestId('pipeline-open-node-review'));

    // 切到交接包 Tab
    const handoffTab = await screen.findByText(/交接包（Handoff）/);
    fireEvent.click(handoffTab);

    const textarea = await screen.findByPlaceholderText(
      /输入需要携带给下一个节点的上下文/,
    );
    fireEvent.change(textarea, { target: { value: '请附带回归测试编号' } });
    fireEvent.click(screen.getByTestId('pipeline-handoff-save-btn'));

    await waitFor(() => {
      expect(mockEditHandoff).toHaveBeenCalledWith(
        'default',
        'run-1',
        'review',
        expect.objectContaining({
          expectedVersion: 1,
          downstreamContextMode: 'append',
          downstreamMessageMarkdown: '请附带回归测试编号',
        }),
      );
      expect(mockGetRun).toHaveBeenCalledWith('default', 'run-1');
    });
    expect(mockSendNodeMessage).not.toHaveBeenCalled();
  });
});
