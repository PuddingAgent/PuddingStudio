import { plainText } from '@/taskPresentation';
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
  errorCode?: number;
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
    messageText.includes('abort') ||
    messageText.includes('cancel')
  );
};

// Do not expose request URLs, response bodies or internal diagnostics in a toast.
const showHttpRequestError = (error: any) => {
  const status = Number(error?.response?.status ?? error?.status);
  const data = error?.response?.data;
  const reason = typeof data === 'string' ? data : data?.message || data?.title || data?.code;
  if (status === 403) return message.error('没有操作权限，请联系工作区管理员。');
  if (status === 401) return message.error('登录已失效，请重新登录。');
  const fallback = status === 409 ? '内容已更新，请刷新后重试。'
    : status > 0 ? '请求未完成，请稍后重试。' : '网络请求失败，请检查连接或刷新页面';
  return message.error(plainText(reason, fallback));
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
      const { success, data, errorCode, errorMessage, showType } =
        res as unknown as ResponseStructure;
      if (!success) {
        const error: any = new Error(errorMessage);
        error.name = 'BizError';
        error.info = { errorCode, errorMessage, showType, data };
        throw error; // 抛出自制的错误
      }
    },
    // 错误接收及处理
    errorHandler: (error: any, opts: any) => {
      if (opts?.skipErrorHandler) throw error;
      if (isAbortLikeError(error)) return;
      // 我们的 errorThrower 抛出的错误。
      if (error.name === 'BizError') {
        const errorInfo: ResponseStructure | undefined = error.info;
        if (errorInfo) {
          const userMessage = plainText(errorInfo.errorMessage);
          switch (errorInfo.showType) {
            case ErrorShowType.SILENT:
              // do nothing
              break;
            case ErrorShowType.WARN_MESSAGE:
              message.warning(userMessage);
              break;
            case ErrorShowType.ERROR_MESSAGE:
              message.error(userMessage);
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
              message.error(userMessage);
          }
        }
      } else if (error.response) {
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
      // 401 → 清除 Token 并跳回登录页
      if ((response as any).status === 401) {
        localStorage.removeItem('pudding_token');
        if (window.location.pathname !== '/user/login') {
          window.location.href = '/user/login';
        }
        return response;
      }
      const { data } = response as unknown as ResponseStructure;
      if (data?.success === false) {
        message.error('请求失败！');
      }
      return response;
    },
  ],
};
