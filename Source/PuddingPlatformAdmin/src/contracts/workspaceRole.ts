export type WorkspaceRole = 'viewer' | 'reporter' | 'qa' | 'developer' | 'manager';

export const workspaceRoleOptions: { value: WorkspaceRole; label: string }[] = [
  { value: 'viewer', label: '查看者' },
  { value: 'reporter', label: '反馈者' },
  { value: 'qa', label: '测试 QA' },
  { value: 'developer', label: '开发者' },
  { value: 'manager', label: '主管' },
];

type AccessLevel = string | number | null;

export function resolveWorkspaceRole({
  role, accessLevel,
}: { role?: string | null; accessLevel?: AccessLevel }): WorkspaceRole {
  // 存量空角色按原等级解释。显式角色优先，无法识别时只允许查看。
  if (role?.trim()) {
    return workspaceRoleOptions.find(item => item.value === role.trim())?.value ?? 'viewer';
  }
  if (accessLevel === 'Manage' || accessLevel === 'Admin' || accessLevel === 3) return 'manager';
  if (accessLevel === 'Write' || accessLevel === 2) return 'developer';
  return 'viewer';
}

export function workspaceRoleFor(workspace: {
  currentUserRole?: string | null;
  currentUserAccessLevel?: AccessLevel;
}): WorkspaceRole {
  return resolveWorkspaceRole({
    role: workspace.currentUserRole,
    accessLevel: workspace.currentUserAccessLevel,
  });
}

export function roleAccessLevel(role: WorkspaceRole) {
  return role === 'manager' ? 'Manage' : role === 'developer' ? 'Write' : 'ReadOnly';
}

export function canDevelop(role: WorkspaceRole) {
  return roleAccessLevel(role) !== 'ReadOnly';
}

export function canReview(role: WorkspaceRole) {
  return role === 'qa' || canDevelop(role);
}
