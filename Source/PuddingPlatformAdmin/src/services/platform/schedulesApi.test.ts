import { request } from '@umijs/max';
import {
  createWorkspaceSchedule,
  deleteWorkspaceSchedule,
  formatScheduleError,
  getWorkspaceSchedule,
  listWorkspaceScheduleRuns,
  listWorkspaceSchedules,
  previewWorkspaceSchedule,
  SCHEDULE_ERROR_CODE_WIRES,
  toggleWorkspaceSchedule,
  triggerWorkspaceScheduleNow,
  updateWorkspaceSchedule,
} from './schedulesApi';

jest.mock('@umijs/max', () => ({
  request: jest.fn(),
}));

const mockedRequest = request as jest.Mock;

describe('schedulesApi 冻结契约客户端与错误映射', () => {
  beforeEach(() => {
    mockedRequest.mockReset();
    mockedRequest.mockResolvedValue({});
  });

  it('所有 9 个端点路径、HTTP 方法与参数严格对齐冻结契约', async () => {
    await listWorkspaceSchedules('ws/alpha');
    expect(mockedRequest).toHaveBeenLastCalledWith(
      '/api/workspaces/ws%2Falpha/schedules',
      { method: 'GET' },
    );

    await getWorkspaceSchedule('default', 'sch-1');
    expect(mockedRequest).toHaveBeenLastCalledWith(
      '/api/workspaces/default/schedules/sch-1',
      { method: 'GET' },
    );

    const createBody = {
      name: '每日早报',
      cronExpression: '0 9 * * *',
      timeZoneId: 'Asia/Shanghai',
      handler: 'workspace_task' as const,
      payload: { title: '汇总早报', autoDispatchEnabled: true },
      catchUpPolicy: 'skip' as const,
      concurrencyPolicy: 'forbid' as const,
      isEnabled: true,
    };
    await createWorkspaceSchedule('default', createBody);
    expect(mockedRequest).toHaveBeenLastCalledWith(
      '/api/workspaces/default/schedules',
      { method: 'POST', data: createBody },
    );

    const updateBody = { ...createBody, expectedRevision: 3 };
    await updateWorkspaceSchedule('default', 'sch-1', updateBody);
    expect(mockedRequest).toHaveBeenLastCalledWith(
      '/api/workspaces/default/schedules/sch-1',
      { method: 'PUT', data: updateBody },
    );

    await toggleWorkspaceSchedule('default', 'sch-1', {
      isEnabled: false,
      expectedRevision: 3,
    });
    expect(mockedRequest).toHaveBeenLastCalledWith(
      '/api/workspaces/default/schedules/sch-1/toggle',
      { method: 'POST', data: { isEnabled: false, expectedRevision: 3 } },
    );

    await triggerWorkspaceScheduleNow('default', 'sch-1', {
      ignoreConcurrency: true,
    });
    expect(mockedRequest).toHaveBeenLastCalledWith(
      '/api/workspaces/default/schedules/sch-1/trigger-now',
      { method: 'POST', data: { ignoreConcurrency: true } },
    );

    await deleteWorkspaceSchedule('default', 'sch-1');
    expect(mockedRequest).toHaveBeenLastCalledWith(
      '/api/workspaces/default/schedules/sch-1',
      { method: 'DELETE' },
    );

    await listWorkspaceScheduleRuns('default', 'sch-1', 20);
    expect(mockedRequest).toHaveBeenLastCalledWith(
      '/api/workspaces/default/schedules/sch-1/runs',
      { method: 'GET', params: { limit: 20 } },
    );

    await listWorkspaceScheduleRuns('default', 'sch-1', 20, 40);
    expect(mockedRequest).toHaveBeenLastCalledWith(
      '/api/workspaces/default/schedules/sch-1/runs',
      { method: 'GET', params: { limit: 20, offset: 40 } },
    );

    await previewWorkspaceSchedule('default', {
      cronExpression: '0 9 * * *',
      timeZoneId: 'Asia/Shanghai',
      count: 3,
    });
    expect(mockedRequest).toHaveBeenLastCalledWith(
      '/api/workspaces/default/schedules/preview',
      {
        method: 'POST',
        data: {
          cronExpression: '0 9 * * *',
          timeZoneId: 'Asia/Shanghai',
          count: 3,
        },
      },
    );
  });

  it('所有冻结错误码与 403/404 均映射为友好中文提示', () => {
    for (const code of SCHEDULE_ERROR_CODE_WIRES) {
      const text = formatScheduleError({
        response: { status: 400, data: { code } },
      });
      expect(text).toMatch(/[\u4e00-\u9fff]/);
      expect(text).not.toContain(code);
    }

    expect(
      formatScheduleError({
        response: { status: 400, data: { code: 'schedule.interval_too_short' } },
      }),
    ).toContain('5 分钟');

    expect(
      formatScheduleError({
        response: { status: 403, data: {} },
      }),
    ).toContain('只读权限');
  });
});
