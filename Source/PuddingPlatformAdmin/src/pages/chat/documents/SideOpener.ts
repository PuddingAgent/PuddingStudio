import { createContext, type ReactNode } from 'react';
import type { ResourceRef } from '../references/resourceRef';

export type SideOpenRequest = {
  path: string;
  ref?: ResourceRef;
  canPreview?: boolean;
};

/** 搜索摘要和草稿动作只在副栏有效，不写入资源标签及最近关闭记录。 */
export type SearchPin = {
  search: { path: string } | { content: ReactNode };
  onQuote?: () => void;
};

/**
 * Studio 提供的并排副栏入口。聊天里的文件链接优先在副栏打开，
 * 不切走当前对话；没有提供者（任务页、独立预览页）时仍沿用抽屉。
 */
export const SideOpener = createContext<
  ((target: SideOpenRequest) => void) | null
>(null);
