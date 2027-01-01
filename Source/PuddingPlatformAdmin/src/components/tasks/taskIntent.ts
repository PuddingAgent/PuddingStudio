import type { CreateTaskRequest, TaskModule } from '@/contracts/tasks';

export const kindNames = { requirement: '需求', defect: '缺陷', issue: '问题', task: '任务' };
export const taskTypeNames = {
  general: '通用',
  implementation: '开发',
  test: '测试',
  review: '评审',
  research: '调研',
  documentation: '文档',
  deployment: '部署',
  operations: '运维',
};

export type CreationMode = 'todo' | 'assign' | 'staged' | 'launch' | 'scheduled';

export function inferTaskType(kind: CreateTaskRequest['workItemKind']) {
  if (kind === 'defect') return 'implementation';
  if (kind === 'requirement') return 'research';
  return 'general';
}

// 只有选择「立即执行」后才解析具体启动流程。调度限制始终优先于直启。
export function creationRoute(mode: CreationMode, kind: CreateTaskRequest['workItemKind'], configured: boolean) {
  // 切换类型或恢复草稿时，旧的启动方式和调度设置不能让问题绕过分诊。
  if (kind === 'issue') return 'todo';
  if (mode === 'todo' || mode === 'assign') return mode;
  if (configured || mode === 'scheduled') return 'scheduled';
  if (mode === 'staged' && (kind === 'defect' || kind === 'requirement')) return 'staged';
  return 'launch';
}

export function taskDraft(text: string) {
  const description = text.trim();
  const workItemKind = /缺陷|报错|崩溃|闪退|无法|失效|修复|修好|丢失|未生效|仍(?:是|显示)旧|\bbug\b/i.test(description)
    ? 'defect' as const : 'requirement' as const;
  const title = Array.from(description.split(/\r?\n/, 1)[0]).slice(0, 80).join('');
  return { workItemKind, title, description };
}

// 只用明确填写的范围或所选模块的预设，聊天正文中的路径不参与推断。
export function resolveScopes(text: string, modules: TaskModule[], id?: string) {
  const paths = text.trim() ? text.split(/\r?\n/) : modules.find(m => m.moduleId === id)?.defaultWriteScopes ?? [];
  return paths.map(path => path.trim()).filter(Boolean);
}

export function planIntent(input: CreateTaskRequest): CreateTaskRequest {
  const defect = input.workItemKind === 'defect';
  const quick = defect && !!input.writeScopes?.length;
  const goal = input.description?.trim() || input.title;
  const checks = defect
    ? '记录复现步骤和修复前后的差异，补充回归用例，由另一名智能体验证。'
    : '先确认需求边界与可验证的结果，再交付实现和独立验收记录。';
  return {
    ...input,
    taskType: input.taskType || inferTaskType(input.workItemKind),
    description: goal,
    acceptanceCriteria: input.acceptanceCriteria?.trim() || checks,
    autoDispatchEnabled: true,
    dispatchPolicyTemplateId: quick ? 'quick_fix_fast' : 'standard_dev_6',
  };
}
