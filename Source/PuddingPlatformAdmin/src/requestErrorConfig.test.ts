import { render, screen } from '@testing-library/react';
import { subscribeWorkspaceAccessDenied } from '@/utils/workspaceAccessEvents';
import {
  RECENT_WORKSPACE_VISIT_KEY,
  rememberWorkspaceVisit,
} from '@/utils/workspaceNavigation';
import { errorConfig } from './requestErrorConfig';

const mockMessageError = jest.fn();
const mockMessageWarning = jest.fn();

jest.mock('antd', () => ({
  message: {
    error: (...args: unknown[]) => mockMessageError(...args),
    warning: (...args: unknown[]) => mockMessageWarning(...args),
  },
  notification: {
    open: jest.fn(),
  },
}));

const handleError = (error: unknown, opts?: Record<string, unknown>) => {
  const handler = errorConfig.errorConfig?.errorHandler as (
    error: unknown,
    opts?: unknown,
  ) => void;
  handler(error, opts);
};

describe('request error handling', () => {
  beforeEach(() => {
    mockMessageError.mockReset();
    mockMessageWarning.mockReset();
    localStorage.clear();
  });

  it('does not show toast noise for expected aborted requests', () => {
    handleError({
      name: 'AbortError',
      message: 'signal is aborted without reason',
      response: {
        status: 0,
        config: { method: 'get', url: '/api/sessions/session-a/events/stream' },
      },
    });

    expect(mockMessageError).not.toHaveBeenCalled();
  });

  it('does not render unknown request metadata as question marks for status zero errors', () => {
    handleError({
      response: {
        status: 0,
        data: undefined,
      },
    });

    expect(mockMessageError.mock.calls[0][0]).toBe('网络请求失败，请检查连接或刷新页面');
  });

  it('keeps real backend HTTP errors actionable', () => {
    handleError({
      response: {
        status: 500,
        config: { method: 'post', url: '/api/chat' },
        data: { title: 'LLM 调用失败' },
      },
    });

    expect(mockMessageError.mock.calls[0][0]).toBe('LLM 调用失败');
  });

  it.each([
    [403, 'Forbidden', '没有操作权限'],
    [409, { code: 'completion_requires_gate' }, '请先完成交付验收'],
    [500, { detail: 'unknown_failure' }, '操作未完成'],
    [500, '{"message":"unknown_failure"}', '操作未完成'],
  ])('hides technical response data (%i)', (status, data, expected) => {
    handleError({ response: { status, data, config: { url: '/api/private_name' } } });
    const { container } = render(mockMessageError.mock.calls[0][0]);
    const details = container.querySelector('details');
    if (details) {
      expect(details.open).toBe(false);
      details.remove();
    }
    expect(container.textContent).toContain(expected);
    expect(container.textContent).not.toMatch(/Forbidden|[{}_]/);
  });

  it('keeps the unknown identifier collapsed without exposing response metadata', () => {
    handleError({ response: { status: 500, data: { message: '失败', code: 'new_server_fault', token: 'sensitive' } } });
    const { container } = render(mockMessageError.mock.calls[0][0]);
    expect(screen.getByText('new_server_fault').closest('details')?.open).toBe(false);
    expect(container.textContent).not.toContain('sensitive');
  });

  it('routes expired login to the admin login page', () => {
    rememberWorkspaceVisit({ userId: 'u1', workspaceId: 'ws-1' });
    handleError({ response: { status: 401 } });
    expect(localStorage.getItem(RECENT_WORKSPACE_VISIT_KEY)).toBeNull();
    render(mockMessageError.mock.calls[0][0]);
    expect(screen.getByRole('link', { name: '重新登录' }).getAttribute('href')).toBe('/admin/user/login');
  });

  it('honors silent business errors and maps a separate errorCode', () => {
    const info = { errorCode: 'insufficient_quota', errorMessage: '服务暂不可用' };
    handleError({ name: 'BizError', info: { ...info, showType: 0 } });
    expect(mockMessageError).not.toHaveBeenCalled();
    handleError({ name: 'BizError', info: { ...info, showType: 2 } });
    render(mockMessageError.mock.calls[0][0]);
    expect(screen.getByRole('link', { name: '查看模型额度' }).getAttribute('href')).toBe('/admin/llm-resource-pool');
  });

  it('does not toast when the call site opts out via skipErrorHandler', () => {
    // 已知的暂时不可用（如 context-health 的 409 context_window_unresolved）由调用方
    // 自己降级成 unknown；全局 handler 不得再弹一次错误 toast。
    expect(() =>
      handleError(
        {
          response: {
            status: 409,
            config: { method: 'get', url: '/api/sessions/legacy-session/context-health' },
            data: {
              code: 'context_window_unresolved',
              message: '无法解析当前 Session 的上下文窗口。',
            },
          },
        },
        { skipErrorHandler: true },
      ),
    ).toThrow();
    expect(mockMessageError).not.toHaveBeenCalled();
  });

  it('broadcasts 403 workspace_access_denied to active guards without duplicate error toast', () => {
    const received: unknown[] = [];
    const unsubscribe = subscribeWorkspaceAccessDenied((detail) => {
      received.push(detail);
      return true;
    });

    try {
      handleError({
        response: {
          status: 403,
          data: {
            code: 'workspace_access_denied',
            workspaceId: 'default',
            message: '无权访问默认工作空间',
          },
        },
      });

      expect(received).toEqual([
        { workspaceId: 'default', message: '无权访问默认工作空间' },
      ]);
      expect(mockMessageError).not.toHaveBeenCalled();
      expect(mockMessageWarning).not.toHaveBeenCalled();
    } finally {
      unsubscribe();
    }

    // 若页面无守卫监听，兜底温和 warning 提示
    handleError({
      response: {
        status: 403,
        data: {
          code: 'workspace_access_denied',
          workspaceId: 'default',
          message: '无权访问默认工作空间',
        },
      },
    });
    expect(mockMessageWarning).toHaveBeenCalledWith('无权访问默认工作空间', 6);
  });

  it('still notifies the guard on a silent access denial and preserves caller error handling', () => {
    const listener = jest.fn();
    const unsubscribe = subscribeWorkspaceAccessDenied(listener);
    try {
      const data = { code: 'workspace_access_denied', workspaceId: 'ws' };
      expect(() => handleError({ response: { status: 403, data } }, { skipErrorHandler: true })).toThrow();
      expect(listener).toHaveBeenCalledWith(expect.objectContaining({ workspaceId: 'ws' }));
      expect(mockMessageWarning).not.toHaveBeenCalled();
    } finally {
      unsubscribe();
    }
  });

  it('shows clear readonly warning on 403 workspace_write_denied', () => {
    rememberWorkspaceVisit({ userId: 'u1', workspaceId: 'ws-ro' });
    handleError({
      response: {
        status: 403,
        data: {
          code: 'workspace_write_denied',
          workspaceId: 'ws-ro',
          requiredLevel: 'Write',
          message: '该工作空间为只读权限',
        },
      },
    });

    expect(mockMessageWarning).toHaveBeenCalledWith('该工作空间为只读权限', 6);
    expect(localStorage.getItem(RECENT_WORKSPACE_VISIT_KEY)).not.toBeNull();
    expect(mockMessageError).not.toHaveBeenCalled();
  });

  it('clears recent workspace visit cache when response interceptor receives 401', () => {
    rememberWorkspaceVisit({ userId: 'u1', workspaceId: 'ws-1' });
    expect(localStorage.getItem(RECENT_WORKSPACE_VISIT_KEY)).not.toBeNull();

    const interceptor = errorConfig.responseInterceptors?.[0] as (
      res: unknown,
    ) => unknown;
    interceptor({ status: 401 });

    expect(localStorage.getItem(RECENT_WORKSPACE_VISIT_KEY)).toBeNull();
  });
});
