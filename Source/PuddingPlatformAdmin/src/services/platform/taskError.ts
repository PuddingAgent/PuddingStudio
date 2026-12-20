import type { TaskErrorResponse } from '@/pages/workspace-tasks/types';

export interface ParsedTaskError {
  httpStatus: number;
  body?: TaskErrorResponse;
}

/** 从 axios 错误对象提取 TaskErrorResponse（TB-04 §5.4） */
export function parseTaskError(error: unknown): ParsedTaskError {
  const candidate = error as {
    response?: { status?: unknown; data?: unknown };
  };
  const httpStatus =
    typeof candidate?.response?.status === 'number'
      ? candidate.response.status
      : 0;
  const data = candidate?.response?.data;
  if (data && typeof data === 'object') {
    const body = data as Partial<TaskErrorResponse>;
    if (typeof body.code === 'string' && typeof body.message === 'string') {
      return { httpStatus, body: data as TaskErrorResponse };
    }
  }
  return { httpStatus };
}
