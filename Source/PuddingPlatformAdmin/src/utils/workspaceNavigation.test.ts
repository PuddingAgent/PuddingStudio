import {
  RECENT_WORKSPACE_VISIT_KEY,
  buildChatPath,
  buildChatPathWithQuery,
  buildWorkspaceChatPath,
  buildWorkspacePath,
  buildWorkspaceSettingsPath,
  canManageWorkspaceAccess,
  canWriteWorkspaceAccess,
  clearRecentWorkspaceVisit,
  extractWorkspaceIdFromRoute,
  getCurrentUserCacheKey,
  getWorkspaceAccessLevelLabel,
  isReadOnlyWorkspaceAccess,
  parseWorkspaceRouteContext,
  readRecentWorkspaceVisit,
  rememberWorkspaceVisit,
  replaceWorkspaceIdInRoute,
  resolveDefaultAgent,
  resolveDefaultWorkspace,
  resolveWorkspaceAccess,
  resolveWorkspaceEntryPath,
  resolveWorkspaceRedirect,
} from './workspaceNavigation';

describe('workspace navigation helpers', () => {
  beforeEach(() => {
    localStorage.clear();
  });

  it('builds workspace paths with stable query params inside AdminLayout', () => {
    expect(buildWorkspacePath()).toBe('/workspace');
    expect(buildWorkspaceSettingsPath('default')).toBe('/workspace/default');
    expect(buildWorkspaceSettingsPath('team/a', 'channels')).toBe('/workspace/team%2Fa?tab=channels');
    expect(buildChatPath({ workspaceId: 'default', agentId: 'agent-1', sessionId: 'session 1' }))
      .toBe('/chat?workspaceId=default&agentId=agent-1&sessionId=session+1');
    expect(buildWorkspaceChatPath('default')).toBe('/chat?workspaceId=default');
  });

  it('updates chat route params while preserving unrelated query params', () => {
    expect(buildChatPathWithQuery(
      { workspaceId: 'default', agentId: 'agent-2', sessionId: 'session 2' },
      '?debug=1&panel=trace&workspaceId=old&agentId=old&sessionId=old&filter=a+b',
    )).toBe('/chat?debug=1&panel=trace&workspaceId=default&agentId=agent-2&sessionId=session+2&filter=a+b');

    expect(buildChatPathWithQuery(
      { sessionId: null },
      '?debug=1&workspaceId=default&agentId=agent-1&sessionId=session-1',
    )).toBe('/chat?debug=1&workspaceId=default&agentId=agent-1');
  });

  it('parses workspace route context and ignores blank values', () => {
    expect(parseWorkspaceRouteContext('?workspaceId=default&agentId=a&sessionId=s')).toEqual({
      workspaceId: 'default',
      agentId: 'a',
      sessionId: 's',
    });
    expect(parseWorkspaceRouteContext('?workspaceId=%20&agentId=&sessionId=')).toEqual({
      workspaceId: undefined,
      agentId: undefined,
      sessionId: undefined,
    });
  });

  it('resolves default workspace with requested, default, enabled, and fallback order', () => {
    const workspaces = [
      { workspaceId: 'frozen', isEnabled: true, isFrozen: true },
      { workspaceId: 'default', isEnabled: true, isFrozen: false },
      { workspaceId: 'other', isEnabled: true, isFrozen: false },
    ];

    expect(resolveDefaultWorkspace(workspaces, 'other')).toBe('other');
    expect(resolveDefaultWorkspace(workspaces, 'missing')).toBe('default');
    expect(resolveDefaultWorkspace([{ workspaceId: 'only-disabled', isEnabled: false, isFrozen: false }]))
      .toBe('only-disabled');
  });

  it('prefers the only writable workspace when default is inherited read-only', () => {
    const workspaces = [
      { workspaceId: 'default', currentUserAccessLevel: 'ReadOnly' as const },
      { workspaceId: 'reports', currentUserAccessLevel: 'Manage' as const },
    ];
    expect(resolveDefaultWorkspace(workspaces)).toBe('reports');
    expect(resolveWorkspaceEntryPath(workspaces)).toBe('/chat?workspaceId=reports');
    expect(resolveDefaultWorkspace(workspaces, 'default')).toBe('default');
  });

  it('resolves default agent with requested and enabled priority', () => {
    const agents = [
      { agentId: 'disabled', isEnabled: false, isFrozen: false },
      { agentId: 'active', isEnabled: true, isFrozen: false },
    ];

    expect(resolveDefaultAgent(agents, 'active')).toBe('active');
    expect(resolveDefaultAgent(agents, 'disabled')).toBe('active');
    expect(resolveDefaultAgent([{ agentId: 'fallback', isEnabled: false, isFrozen: false }]))
      .toBe('fallback');
  });

  it('stores and clears the recent workspace visit safely', () => {
    rememberWorkspaceVisit({ userId: 'alice', workspaceId: 'default', agentId: 'agent-1', visitedAt: 123 });

    expect(JSON.parse(localStorage.getItem(RECENT_WORKSPACE_VISIT_KEY) ?? '{}')).toEqual({
      userId: 'alice',
      workspaceId: 'default',
      agentId: 'agent-1',
      visitedAt: 123,
    });
    expect(readRecentWorkspaceVisit('alice')).toEqual({
      userId: 'alice',
      workspaceId: 'default',
      agentId: 'agent-1',
      visitedAt: 123,
    });

    clearRecentWorkspaceVisit();
    expect(readRecentWorkspaceVisit('alice')).toBeUndefined();
  });

  it('never uses a display name or a missing identity to read or overwrite another account’s visit', () => {
    rememberWorkspaceVisit({ userId: 'alice', workspaceId: 'private', agentId: 'a' });
    const unknown = getCurrentUserCacheKey({ name: 'alice' });
    expect(unknown).toBeUndefined();
    expect(readRecentWorkspaceVisit(unknown)).toBeUndefined();
    expect(readRecentWorkspaceVisit('   ')).toBeUndefined();
    rememberWorkspaceVisit({ userId: unknown, workspaceId: 'other' });
    expect(readRecentWorkspaceVisit('alice')?.workspaceId).toBe('private');
  });

  it('chooses chat entry by recent visit or single workspace, then falls back to the list page', () => {
    expect(resolveWorkspaceEntryPath([
      { workspaceId: 'default', currentUserAccessLevel: 'Write', isEnabled: true, isFrozen: false },
      { workspaceId: 'team', currentUserAccessLevel: 'Write', isEnabled: true, isFrozen: false },
    ], { workspaceId: 'team', agentId: 'agent-1' }))
      .toBe('/chat?workspaceId=team&agentId=agent-1');

    expect(resolveWorkspaceEntryPath([
      { workspaceId: 'default', currentUserAccessLevel: 'Write', isEnabled: true, isFrozen: false },
    ])).toBe('/chat?workspaceId=default');

    expect(resolveWorkspaceEntryPath([
      { workspaceId: 'default', currentUserAccessLevel: 'Write', isEnabled: true, isFrozen: false },
      { workspaceId: 'team', currentUserAccessLevel: 'Write', isEnabled: true, isFrozen: false },
    ])).toBe('/workspace');
  });


  it.each(['viewer', 'reporter', 'qa', 'unknown'])('显式 %s 优先于旧等级，隐藏研发入口，保留扫码目标', currentUserRole => {
    const items = [{ workspaceId: 'w /', currentUserRole, currentUserAccessLevel: 'Manage' as const }];
    const portal = '/workspace/w%20%2F/feedback';
    expect(resolveWorkspaceEntryPath(items, { workspaceId: 'w /', agentId: 'a' })).toBe(portal);
    expect(resolveWorkspaceRedirect(items, '/workspace/w%20%2F/workflows').target).toBe(portal);
    const download = '/workspace/w%20%2F/artifacts?download=apk1';
    expect(resolveWorkspaceRedirect(items, download).target).toBe(download);
  });

  it('空角色按原等级选择研发台或门户，缺失等级按查看者处理', () => {
    const ws = { workspaceId: 'w', currentUserRole: '' };
    expect(resolveWorkspaceEntryPath([ws])).toBe('/workspace/w/feedback');
    expect(resolveWorkspaceEntryPath([{ ...ws, currentUserAccessLevel: 'ReadOnly' }])).toBe('/workspace/w/feedback');
    expect(resolveWorkspaceEntryPath([{ ...ws, currentUserAccessLevel: 'Manage' }])).toBe('/chat?workspaceId=w');
    expect(resolveWorkspaceEntryPath([{ ...ws, currentUserRole: 'developer' }])).toBe('/chat?workspaceId=w');
  });

  it('isolates recent workspace visit by userId and clears stale cross-user entries', () => {
    rememberWorkspaceVisit({
      userId: 'user-a',
      workspaceId: 'default',
      agentId: 'agent-1',
      visitedAt: 500,
    });

    expect(readRecentWorkspaceVisit('user-a')).toEqual({
      userId: 'user-a',
      workspaceId: 'default',
      agentId: 'agent-1',
      visitedAt: 500,
    });

    // 切换账号 B 读取时必须忽略并清理上一用户的缓存
    expect(readRecentWorkspaceVisit('user-b')).toBeUndefined();
    expect(localStorage.getItem(RECENT_WORKSPACE_VISIT_KEY)).toBeNull();

    // 旧版无 userId 的遗留脏数据在传入当前 userId 时也会被清理
    localStorage.setItem(
      RECENT_WORKSPACE_VISIT_KEY,
      JSON.stringify({ workspaceId: 'default', visitedAt: 100 }),
    );
    expect(readRecentWorkspaceVisit('user-b')).toBeUndefined();
    expect(localStorage.getItem(RECENT_WORKSPACE_VISIT_KEY)).toBeNull();
  });

  it('resolves workspace access into ok, denied, and empty states', () => {
    const workspaces = [
      {
        workspaceId: 'ws-alpha',
        name: 'Alpha',
        isEnabled: true,
        isFrozen: false,
        currentUserAccessLevel: 'Write' as const,
      },
      {
        workspaceId: 'ws-beta',
        name: 'Beta',
        isEnabled: true,
        isFrozen: false,
        currentUserAccessLevel: 'ReadOnly' as const,
      },
    ];

    expect(resolveWorkspaceAccess([], 'default')).toEqual({
      status: 'empty',
      requestedWorkspaceId: 'default',
      availableWorkspaces: [],
    });

    expect(resolveWorkspaceAccess(workspaces, 'default')).toEqual({
      status: 'denied',
      requestedWorkspaceId: 'default',
      availableWorkspaces: workspaces,
    });

    expect(resolveWorkspaceAccess(workspaces, 'ws-alpha')).toEqual({
      status: 'ok',
      workspace: workspaces[0],
      requestedWorkspaceId: 'ws-alpha',
      availableWorkspaces: workspaces,
    });

    expect(resolveWorkspaceAccess(workspaces)).toEqual({
      status: 'ok',
      workspace: workspaces[0],
      availableWorkspaces: workspaces,
    });
  });

  it('extracts and replaces workspaceId in route targets while clearing stale chat params', () => {
    expect(extractWorkspaceIdFromRoute('/chat?workspaceId=default&agentId=a1')).toBe('default');
    expect(extractWorkspaceIdFromRoute('/workspace/team%2Fa?tab=members')).toBe('team/a');
    expect(extractWorkspaceIdFromRoute('/workflows?workspace=ws-1')).toBe('ws-1');
    expect(extractWorkspaceIdFromRoute('/workspace')).toBeUndefined();
    expect(extractWorkspaceIdFromRoute('/workspace/locked/workflows?workspace=other')).toBe('locked');
    expect(extractWorkspaceIdFromRoute('/workspace-tasks?workspace=locked&workspaceId=other')).toBe('locked');
    expect(replaceWorkspaceIdInRoute(
      '/workspace-tasks?workspace=locked&workspaceId=other&sessionId=s&agentId=a', 'allowed',
    )).toBe('/workspace-tasks?workspace=allowed');

    expect(
      replaceWorkspaceIdInRoute('/chat?workspaceId=default&agentId=a1&sessionId=s1', 'ws-alpha'),
    ).toBe('/chat?workspaceId=ws-alpha');
    expect(
      replaceWorkspaceIdInRoute('/workspace/default?tab=members', 'ws-alpha'),
    ).toBe('/workspace/ws-alpha?tab=members');
    expect(
      replaceWorkspaceIdInRoute('/workflows?workspace=default', 'ws-alpha'),
    ).toBe('/workflows?workspace=ws-alpha');
  });

  it('按实际路由优先级校验目标，切换空间时清除旧参数', () => {
    const path = '/workspace/old/workflows?workspaceId=ok&agentId=a&sessionId=s';
    const tasks = '/workspace-tasks?workspace=old&workspaceId=ok&taskId=t';
    const one = [{ workspaceId: 'ok', currentUserRole: 'developer' }];
    expect(resolveWorkspaceRedirect(one, '/chat?workspaceId=ok&sessionId=s').target)
      .toBe('/chat?workspaceId=ok&sessionId=s');
    expect(resolveWorkspaceRedirect([], path).target).toBe('/welcome');
    expect(resolveWorkspaceRedirect(one, path).target).toBe('/workspace/ok/workflows');
    expect(resolveWorkspaceRedirect(one, tasks).target).toBe('/workspace-tasks?workspace=ok');
    expect(resolveWorkspaceRedirect(one, tasks).notice).toBeTruthy();
    expect(resolveWorkspaceRedirect([...one, { workspaceId: 'two' }], tasks).target).toBe(tasks);
  });

  it('evaluates access level helpers safely including gradual deployment fallback', () => {
    expect(getWorkspaceAccessLevelLabel('Admin')).toBe('可管理');
    expect(getWorkspaceAccessLevelLabel('Manage')).toBe('可管理');
    expect(getWorkspaceAccessLevelLabel('Write')).toBe('可读写');
    expect(getWorkspaceAccessLevelLabel('ReadOnly')).toBe('只读');
    expect(getWorkspaceAccessLevelLabel(undefined)).toBe('');

    expect(isReadOnlyWorkspaceAccess('ReadOnly')).toBe(true);
    expect(isReadOnlyWorkspaceAccess('Write')).toBe(false);
    expect(isReadOnlyWorkspaceAccess(undefined)).toBe(false);

    expect(canWriteWorkspaceAccess('ReadOnly')).toBe(false);
    expect(canWriteWorkspaceAccess('Write')).toBe(true);
    expect(canWriteWorkspaceAccess('Manage')).toBe(true);
    expect(canWriteWorkspaceAccess(undefined)).toBe(true);

    // Manage 成员即使非全局 Admin 也具备工作空间管理权限
    expect(canManageWorkspaceAccess('Manage', false)).toBe(true);
    expect(canManageWorkspaceAccess('Admin', false)).toBe(true);
    expect(canManageWorkspaceAccess('Write', false)).toBe(false);
    expect(canManageWorkspaceAccess('ReadOnly', false)).toBe(false);
    expect(canManageWorkspaceAccess('Write', true)).toBe(true);
    expect(canManageWorkspaceAccess(undefined, false)).toBe(true);
  });
});
