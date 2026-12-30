import type { ReactNode } from 'react';
import type { TaskDto } from '@/contracts/tasks';
import type { WorkspaceAgentDto } from '@/services/platform/api';

/** 搜索摘要和草稿动作只在副栏有效，不写入资源标签及最近关闭记录。 */
export type SearchPin = {
  search: { path: string } | { content: ReactNode };
  onQuote?: () => void;
};

export type SearchScope = {
  workspaceId: string;
  agentId?: string;
  agents?: WorkspaceAgentDto[];
  tasks?: TaskDto[];
  onPin?: (pin: SearchPin) => void;
  openTask?: (task: TaskDto) => void;
  quote?: (text: string) => void;
  navigate?: (path: string) => void;
};
export type SearchStart = 'all' | 'history' | 'quick' | 'commands';
