import { errorContent } from '@/components/RecoveryMessage';
import {
  emitWorkspaceAccessDenied,
  isWorkspaceAccessDeniedError,
  isWorkspaceWriteDeniedError,
} from '@/utils/workspaceAccessEvents';
import { clearRecentWorkspaceVisit } from '@/utils/workspaceNavigation';
import type { RequestOptions } from '@@/plugin-request/request';
import type { RequestConfig } from '@umijs/max';
import { message, notification } from 'antd';

// 错误处理方案： 错误类型
enum ErrorShowType {
  SILENT = 0,
  WARN_MESSAGE = 1,
  ERROR_MESSAGE = 2,
  NOTIFICATION = 3,
  REDIRECT = 9,
}
// 与后端约定的响应数据格式
interface ResponseStructure {
  success: boolean;
  data: any;
  errorCode?: number | string;
  code?: string;
  message?: string;
  errorMessage?: string;
  showType?: ErrorShowType;
}

const readText = (value: unknown): string =>
  typeof value === 'string' ? value : '';

const isAbortLikeError = (error: any): boolean => {
  const name = readText(error?.name) || readText(error?.cause?.name);
  const code = readText(error?.code) || readText(error?.cause?.code);
  const messageText = [
    error?.message,
    error?.cause?.message,
    error?.response?.statusText,
  ]
    .map(readText)
    .join(' ')
    .toLowerCase();

  return (
    name === 'AbortError' ||
    code === 'ERR_CANCELED' ||
    code === 'ECONNABORTED' ||
    (!error?.response?.status && error?.name !== 'BizError' &&
      (messageText.includes('abort') || messageText.includes('cancel')))
  );
};

// Do not expose request URLs, response bodies or internal diagnostics in a toast.
const showHttpRequestError = (error: any) => {
  const status = Number(error?.response?.status ?? error?.status);
  const data = error?.response?.data;
  const fallback = status === 409 ? '内容已更新，请刷新后重试。'
    : status > 0 ? '请求未完成，请稍后重试。' : '网络请求失败，请检查连接或刷新页面';
  return message.error(errorContent(data, fallback, { status }), 8);
};

/**
 * @name 错误处理
 * pro 自带的错误处理， 可以在这里做自己的改动
 * @doc https://umijs.org/docs/max/request#配置
 */
export const errorConfig: RequestConfig = {
  // 错误处理： umi@3 的错误处理方案。
  errorConfig: {
    // 错误抛出
    errorThrower: (res) => {
      const { success, data, errorCode, errorMessage, showType, code, message } =
        res as unknown as ResponseStructure;
      if (!success) {
        const error: any = new Error(errorMessage);
        error.name = 'BizError';
        error.info = { errorCode: errorCode ?? code, errorMessage: errorMessage ?? message, showType, data };
        throw error; // 抛出自制的错误
      }
    },
    // 错误接收及处理
    errorHandler: (error: any, opts: any) => {
      // Axios 会把 401/403 送到拒绝分支。静默请求也必须同步已失效的访问权限。
      if (error.response?.status === 401) clearRecentWorkspaceVisit();
      if (opts?.skipErrorHandler) {
        const denied = isWorkspaceAccessDeniedError(error);
        if (denied) emitWorkspaceAccessDenied(denied);
        throw error;
      }
      if (isAbortLikeError(error)) return;
      // 我们的 errorThrower 抛出的错误。
      if (error.name === 'BizError') {
        const errorInfo: ResponseStructure | undefined = error.info;
        if (errorInfo) {
          const userMessage = errorContent(errorInfo);
          switch (errorInfo.showType) {
            case ErrorShowType.SILENT:
              // do nothing
              break;
            case ErrorShowType.WARN_MESSAGE:
              message.warning(userMessage, 8);
              break;
            case ErrorShowType.ERROR_MESSAGE:
              message.error(userMessage, 8);
              break;
            case ErrorShowType.NOTIFICATION:
              notification.open({
                description: userMessage,
                message: '请求未完成',
              });
              break;
            case ErrorShowType.REDIRECT:
              // TODO: redirect
              break;
            default:
              message.error(userMessage, 8);
          }
        }
      } else if (error.response) {
        // 识别工作空间权限 403 错误：交由 WorkspaceAccessGuard 展示引导页，避免仅弹生硬报错
        const accessDenied = isWorkspaceAccessDeniedError(error);
        if (accessDenied) {
          const handledByGuard = emitWorkspaceAccessDenied(accessDenied);
          if (!handledByGuard) {
            message.warning(
              accessDenied.message ||
                (accessDenied.workspaceId
                  ? `您无权访问工作空间「${accessDenied.workspaceId}」，请切换至有权限的工作空间。`
                  : '您无权访问该工作空间，请切换至有权限的工作空间。'),
              6,
            );
          }
          return;
        }
        const writeDenied = isWorkspaceWriteDeniedError(error);
        if (writeDenied) {
          message.warning(
            writeDenied.message ||
              '当前账号对该工作空间仅有只读权限，无法执行此写操作。',
            6,
          );
          return;
        }
        // Axios 的错误：请求成功发出且服务器也响应了状态码，但超出了 2xx 范围
        showHttpRequestError(error);
      } else if (error.request) {
        // 请求已经成功发起，但没有收到响应
        message.error('无响应，请检查网络连接');
      } else {
        // 发送请求时出了点问题
        message.error('请求异常，请重试');
      }
    },
  },

  // 请求拦截器
  requestInterceptors: [
    (config: RequestOptions) => {
      const token = localStorage.getItem('pudding_token');
      // API 响应一律禁止进入浏览器缓存。
      // 2026-09-21 事故：SPA 回退把 523 字节 HTML 当成 /api/skill-hub/* 的 200 响应写进缓存，
      // 服务端修好之后页面仍长期复用那份脏缓存，一直报「返回的不是对象/数组，实际为 HTML 文本」。
      // no-cache 强制每次向服务端复检，从机制上消除这类“僵尸响应”。
      const headers: Record<string, any> = {
        ...config.headers,
        'Cache-Control': 'no-cache',
      };
      if (token) {
        headers.Authorization = `Bearer ${token}`;
      }
      return { ...config, headers };
    },
  ],

  // 响应拦截器
  responseInterceptors: [
    (response) => {
      // 401 → 清除 Token 及最近工作区缓存并跳回登录页
      if ((response as any).status === 401) {
        localStorage.removeItem('pudding_token');
        clearRecentWorkspaceVisit();
        if (window.location.pathname !== '/admin/user/login') {
          window.location.href = '/admin/user/login';
        }
        return response;
      }
      // Business errors are handled once by errorThrower/errorHandler, including SILENT.
      return response;
    },
  ],
};
