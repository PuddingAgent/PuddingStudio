import {
  archiveTask,
  assignTask,
  cancelTask,
  createTask,
  createTaskComment,
  deleteTask,
  getTask,
  listTaskComments,
  listTasks,
  markFailedTask,
  reopenTask,
  requeueTask,
  resumeTask,
  runNowTask,
  updateTask,
} from '@/services/platform/api';

import { confirmConflicts } from '@/components/tasks/ConflictSummary';
import { startPipelineRun } from '@/services/platform/pipelineApi';
import { rootContainer } from '@/app';

jest.mock('@/components/tasks/ConflictSummary', () => ({ confirmConflicts: jest.fn() }));
const mockRequest = jest.fn();

jest.mock('@umijs/max', () => ({
  request: (...args: unknown[]) => mockRequest(...args),
}));

describe('workspace task REST API（TB-04 §5.1，13 端点）', () => {
  beforeEach(() => {
    mockRequest.mockReset();
  });

  it('listTasks：GET + 路径编码 + boardColumn/cursor 参数', async () => {
    mockRequest.mockResolvedValueOnce({
      items: [],
      nextCursor: null,
      totalCount: 0,
    });
    await listTasks('ws/default', {
      boardColumn: 'Todo',
      limit: 100,
      cursor: '5|t1',
    });
    expect(mockRequest).toHaveBeenCalledWith(
      '/api/workspaces/ws%2Fdefault/tasks',
      {
        method: 'GET',
        params: { boardColumn: 'Todo', limit: 100, cursor: '5|t1' },
      },
    );
  });

  it('createTask：POST data', async () => {
    mockRequest.mockResolvedValueOnce({});
    await createTask('default', { title: 't', priority: 'p3' });
    expect(mockRequest).toHaveBeenCalledWith('/api/workspaces/default/tasks', {
      method: 'POST',
      data: { title: 't', priority: 'p3' },
    });
  });

  it('getTask：GET 路径编码 taskId', async () => {
    mockRequest.mockResolvedValueOnce({});
    await getTask('default', 'task/1');
    expect(mockRequest).toHaveBeenCalledWith(
      '/api/workspaces/default/tasks/task%2F1',
      { method: 'GET' },
    );
  });

  it('updateTask：PATCH + CAS expectedVersion', async () => {
    mockRequest.mockResolvedValueOnce({});
    await updateTask('default', 'task/1', {
      expectedVersion: 2,
      title: 'updated',
    });
    expect(mockRequest).toHaveBeenCalledWith(
      '/api/workspaces/default/tasks/task%2F1',
      { method: 'PATCH', data: { expectedVersion: 2, title: 'updated' } },
    );
  });

  it('deleteTask：DELETE', async () => {
    mockRequest.mockResolvedValueOnce(undefined);
    await deleteTask('default', 'task/1');
    expect(mockRequest).toHaveBeenCalledWith(
      '/api/workspaces/default/tasks/task%2F1',
      { method: 'DELETE' },
    );
  });

  it('listTaskComments：GET .../comments', async () => {
    mockRequest.mockResolvedValueOnce([]);
    await listTaskComments('default', 'task/1');
    expect(mockRequest).toHaveBeenCalledWith(
      '/api/workspaces/default/tasks/task%2F1/comments',
      { method: 'GET' },
    );
  });

  it('createTaskComment：POST .../comments', async () => {
    mockRequest.mockResolvedValueOnce({});
    await createTaskComment('default', 'task/1', {
      content: '备注',
      authorKind: 'user',
    });
    expect(mockRequest).toHaveBeenCalledWith(
      '/api/workspaces/default/tasks/task%2F1/comments',
      { method: 'POST', data: { content: '备注', authorKind: 'user' } },
    );
  });

  it('assignTask：POST .../assign', async () => {
    mockRequest.mockResolvedValueOnce([]).mockResolvedValueOnce({});
    await assignTask('default', 't1', { agentId: 'a1', expectedVersion: 1 });
    expect(mockRequest).toHaveBeenCalledWith(
      '/api/workspaces/default/tasks/t1/assign',
      { method: 'POST', data: { agentId: 'a1', expectedVersion: 1 } },
    );
  });

  it('runNowTask：POST .../run-now + windowDecision', async () => {
    mockRequest.mockResolvedValueOnce([]).mockResolvedValueOnce({});
    await runNowTask('default', 't1', {
      agentId: 'a1',
      expectedVersion: 1,
      windowDecision: 'deferred_peak_window',
    });
    expect(mockRequest).toHaveBeenCalledWith(
      '/api/workspaces/default/tasks/t1/run-now',
      {
        method: 'POST',
        data: {
          agentId: 'a1',
          expectedVersion: 1,
          windowDecision: 'deferred_peak_window',
        },
      },
    );
  });

  it.each([
    ['cancelTask', cancelTask, 'cancel'],
    ['reopenTask', reopenTask, 'reopen'],
    ['archiveTask', archiveTask, 'archive'],
    ['markFailedTask', markFailedTask, 'mark-failed'],
    ['resumeTask', resumeTask, 'resume'],
    ['requeueTask', requeueTask, 'requeue'],
  ])('%s：POST .../%s + CommandTaskRequest', async (_name, fn, segment) => {
    mockRequest.mockResolvedValueOnce({});
    await (fn as (ws: string, id: string, body: unknown) => Promise<unknown>)(
      'default',
      't1',
      { expectedVersion: 1, reason: 'r' },
    );
    expect(mockRequest).toHaveBeenCalledWith(
      `/api/workspaces/default/tasks/t1/${segment}`,
      { method: 'POST', data: { expectedVersion: 1, reason: 'r' } },
    );
  });
});

describe('未内嵌并发预警的入口', () => {
  const hit = { taskId: 'peer', paths: ['src'] };
  beforeAll(() => {
    rootContainer(null);
  });
  beforeEach(() => {
    mockRequest.mockReset();
    (confirmConflicts as jest.Mock).mockReset();
  });

  it('拒绝预警后不向服务端派发，工作区和卡号独立编码', async () => {
    mockRequest.mockResolvedValueOnce([hit]);
    (confirmConflicts as jest.Mock).mockResolvedValueOnce(false);
    await expect(assignTask('a/b', 'task#1', { agentId: 'a', expectedVersion: 1 })).rejects.toThrow('取消');
    expect(mockRequest).toHaveBeenCalledTimes(1);
    expect(mockRequest.mock.calls[0][0]).toBe('/api/workspaces/a%2Fb/tasks/task%231/conflicts');
  });

  it('工作流启动前再次核对，确认后只发一次启动请求', async () => {
    mockRequest.mockResolvedValueOnce([hit]).mockResolvedValueOnce([hit]).mockResolvedValueOnce({ runId: 'r' });
    (confirmConflicts as jest.Mock).mockResolvedValueOnce(true);
    await startPipelineRun('ws', { taskId: 't', graphId: 'g' });
    expect(confirmConflicts).toHaveBeenCalledWith('ws', [hit]);
    expect(mockRequest.mock.calls.map(([, options]) => options.method)).toEqual(['GET', 'GET', 'POST']);
  });

  it('检查失败不发起执行', async () => {
    mockRequest.mockRejectedValueOnce(new Error('offline'));
    await expect(runNowTask('ws', 't', { agentId: 'a', expectedVersion: 1, windowDecision: 'deferred_peak_window' }))
      .rejects.toThrow('offline');
    expect(mockRequest).toHaveBeenCalledTimes(1);
  });

  it('复核时冲突变化，需要重新确认，取消后不再派单', async () => {
    const changed = { ...hit, paths: ['docs'] };
    mockRequest.mockResolvedValueOnce([hit]).mockResolvedValueOnce([changed]);
    (confirmConflicts as jest.Mock)
      .mockResolvedValueOnce(true)
      .mockResolvedValueOnce(false);
    await expect(
      assignTask('ws', 't', { agentId: 'a', expectedVersion: 1 }),
    ).rejects.toThrow('取消');
    expect(confirmConflicts).toHaveBeenNthCalledWith(2, 'ws', [changed]);
    expect(mockRequest.mock.calls.map(([, options]) => options.method)).toEqual([
      'GET',
      'GET',
    ]);
  });

  it('已在看板内确认时直接派单，不重复弹窗', async () => {
    mockRequest.mockResolvedValueOnce({});
    await assignTask('ws', 't', { agentId: 'a', expectedVersion: 1 }, 'inline');
    expect(confirmConflicts).not.toHaveBeenCalled();
    expect(mockRequest).toHaveBeenCalledTimes(1);
    expect(mockRequest.mock.calls[0][1].method).toBe('POST');
  });

  it('应用未装配弹窗时不能绕过冲突确认', async () => {
    mockRequest.mockResolvedValueOnce([hit]);
    await jest.isolateModulesAsync(async () => {
      const api = jest.requireActual<typeof import('@/services/platform/api')>(
        '@/services/platform/api',
      );
      await expect(
        api.assignTask('ws', 't', { agentId: 'a', expectedVersion: 1 }),
      ).rejects.toThrow('无法确认任务冲突');
    });
    expect(mockRequest).toHaveBeenCalledTimes(1);
  });
});
