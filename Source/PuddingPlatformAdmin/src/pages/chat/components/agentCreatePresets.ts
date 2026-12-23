import type { CapabilityDto, CliTaskExecutionMode } from '@/services/platform/api';
import type { PermissionMode } from '../types/chatStateTypes';
import { getDefaultCoreCapabilityIds } from './AgentQuickPermissionsSection';

export type AgentSourceKind = 'builtin' | 'cli';
export type CreateScene = 'chat' | 'assist' | 'develop';

export interface CreatePermissions {
  webChatTrustMode: 'verified' | 'restricted';
  permissionMode: PermissionMode;
  selectedCapabilityIds: string[];
  delegationMode: 'text' | 'read' | 'native';
  taskExecutionMode: CliTaskExecutionMode;
}

interface SceneOption {
  title: string;
  builtin: string;
  cli: string;
  delegation: CreatePermissions['delegationMode'];
  taskExecutionMode: CliTaskExecutionMode;
}

export const CREATE_SCENES: Record<CreateScene, SceneOption> = {
  chat: {
    title: '只聊不动手',
    builtin: '回答问题、整理思路，不分配开发工具。',
    cli: '只用文字回复同伴。主对话仍受本机工具自身设置控制。',
    delegation: 'text',
    taskExecutionMode: 'none',
  },
  assist: {
    title: '常规协助 · 高风险问我',
    builtin: '可读写文件和联网，不执行命令。系统按风险审批。',
    cli: '主对话按本机工具的规则审批，同伴只能请求只读检查。',
    delegation: 'read',
    taskExecutionMode: 'readonly',
  },
  develop: {
    title: '深度开发 · 仅红线拦截',
    builtin: '可运行命令。完全访问跳过逐次审批，直到手动撤销。',
    cli: '允许同伴读写文件和执行命令，保留高危操作拦截。仅对可信同伴开放。',
    delegation: 'native',
    taskExecutionMode: 'worktree',
  },
};

export function resolveCreatePermissions(
  scene: CreateScene,
  kind: AgentSourceKind,
  canAdmin: boolean,
  capabilities: CapabilityDto[],
  templateIds: string[] | undefined,
  overrides: Partial<CreatePermissions>,
): CreatePermissions {
  const template = templateIds?.length ? new Set(templateIds) : undefined;
  // 模板只收窄场景授权，不额外引入命令执行或管理能力。
  const selected = kind === 'cli' || scene === 'chat' ? [] :
    getDefaultCoreCapabilityIds(capabilities, scene === 'develop').filter(id => !template || template.has(id));
  // StudioCliRuntime 的 full 会绕过主对话的高危拦截，本机深度开发只开放原生工具委派。
  const full = kind === 'builtin' && scene === 'develop';
  const trust = scene === 'chat' ? 'restricted' : 'verified';
  return {
    webChatTrustMode: canAdmin ? overrides.webChatTrustMode ?? trust : 'restricted',
    permissionMode: canAdmin ? overrides.permissionMode ?? (full ? 'full' : 'auto') : 'auto',
    selectedCapabilityIds: overrides.selectedCapabilityIds ?? selected,
    delegationMode: overrides.delegationMode ?? CREATE_SCENES[scene].delegation,
    taskExecutionMode: overrides.taskExecutionMode ?? CREATE_SCENES[scene].taskExecutionMode,
  };
}
