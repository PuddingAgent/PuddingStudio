import type { Page } from '@playwright/test';

export const workspace = {
  workspaceId: 'default',
  name: '研发协作组',
  teamId: 'team',
  teamName: '研发团队',
  currentUserAccessLevel: 'Manage',
  teamAccessPolicy: 'Write',
  isEnabled: true,
  isFrozen: false,
  memberCount: 3,
  projectBasePath: `D:/projects/${'a'.repeat(64)}`,
  createdAt: '2026-12-01T00:00:00Z',
};

const agent = {
  agentId: 'assistant',
  name: '测试助手',
  mainSessionId: 'main-session',
  isEnabled: true,
  isFrozen: false,
  createdAt: workspace.createdAt,
  updatedAt: workspace.createdAt,
};
const session = {
  sessionId: agent.mainSessionId,
  workspaceId: workspace.workspaceId,
  principalKind: 'agent',
  principalId: agent.agentId,
  agentTemplateId: agent.agentId,
  sessionRole: 'Main',
  createdAt: workspace.createdAt,
  lastActiveAt: workspace.createdAt,
};

// 用固定的权限、目录和空会话验证布局，无需访问真实账号、模型或任务。
const replies: Record<string, unknown> = {
  '/api/login/account': { status: 'ok', token: 'layout-test' },
  '/api/currentUser': {
    data: { name: '测试成员', userid: 'tester', access: 'admin' },
  },
  '/health/ready': { status: 'ready' },
  '/api/workspaces': [workspace],
  '/api/workspaces/default': workspace,
  '/api/workspaces/default/agents': [agent],
  '/api/workspaces/default/nodes': { enabled: false, local: 'local', nodes: [] },
  '/api/workspaces/default/agents/assistant': agent,
  '/api/sessions': [session],
  '/api/sessions/main': session,
  '/api/workspaces/default/agents/assistant/conversation-open': {
    conversationId: agent.mainSessionId,
    snapshotCursor: 0,
    eventHead: 0,
    initialization: 1,
    syncState: 0,
    representationTag: 'empty',
    history: { items: [], hasMore: false },
    visibleTurns: [],
    runtime: { subAgentRuns: [], compactionRunning: false, revision: 0 },
    completeness: 0,
  },
  '/api/workspaces/default/files/tree': {
    workspaceId: 'default',
    rootId: 'project',
    path: '',
    items: [],
    nextOffset: null,
  },
  '/api/workspaces/default/git/worktrees': {
    rootId: 'project',
    isRepository: true,
    data: { items: [] },
  },
  '/api/workspaces/default/git/status': {
    rootId: 'project',
    isRepository: true,
    data: { branch: 'feature/visual-smoke-long-branch-name', changes: [] },
  },
  '/api/workspaces/default/tasks/inbox': { isComplete: true, items: [] },
  '/api/workspaces/default/tasks/catalog': {
    isComplete: true,
    items: [],
    counts: {
      active: 0,
      ended: 0,
      all: 0,
      board: { waiting: 0, attention: 0, running: 0, ready: 0 },
    },
  },
};

export async function mockWorkspace(page: Page) {
  await page.addInitScript(() => {
    // Returning JSON for a streaming request immediately closes it and flashes
    // a reconnect banner over the toolbar. Hold an idle stream until unmount.
    const originalFetch = window.fetch.bind(window);
    window.fetch = (input, init) => {
      const url = new URL(
        input instanceof Request ? input.url : String(input),
        location.href,
      );
      if (
        /^\/api\/(sessions\/[^/]+\/events\/stream|workspaces\/[^/]+\/tasks\/watch)$/.test(
          url.pathname,
        )
      ) {
        const stream = new ReadableStream<Uint8Array>({
          start(controller) {
            init?.signal?.addEventListener('abort', () => controller.close(), {
              once: true,
            });
          },
        });
        return Promise.resolve(
          new Response(stream, {
            headers: { 'Content-Type': 'text/event-stream' },
          }),
        );
      }
      return originalFetch(input, init);
    };
    if (location.pathname !== '/admin/user/login') {
      localStorage.setItem('pudding_token', 'layout-test');
    }
  });
  await page.routeWebSocket('**/*', () => {});
  await page.route(/\/(api|health)\//, async (route) => {
    const { pathname } = new URL(route.request().url());
    await route.fulfill({ json: replies[pathname] ?? [] });
  });
}
