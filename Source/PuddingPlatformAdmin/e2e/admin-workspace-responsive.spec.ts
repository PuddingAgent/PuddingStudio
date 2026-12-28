import { expect, type Locator, type Page, test } from '@playwright/test';

const viewports = [
  { width: 375, height: 812 },
  { width: 390, height: 844 },
  { width: 768, height: 1024 },
];

const workspace = {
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

test.beforeEach(async ({ page }) => {
  await page.addInitScript(() => {
    if (location.pathname !== '/admin/user/login') {
      localStorage.setItem('pudding_token', 'layout-test');
    }
  });
  await page.routeWebSocket('**/*', () => {});
  await page.route(/\/(api|health)\//, async (route) => {
    const { pathname } = new URL(route.request().url());
    await route.fulfill({ json: replies[pathname] ?? [] });
  });
});

async function expectFits(page: Page) {
  await page.evaluate(() => document.fonts.ready.then(() => undefined));
  await expect
    .poll(() =>
      page.evaluate(
        () => document.documentElement.scrollWidth - window.innerWidth,
      ),
    )
    .toBeLessThanOrEqual(0);
  // 后台独立滚动。只测根节点会漏掉被外壳裁切的工具栏和表单。
  for (const pane of await page
    .locator(
      '.pa-content, .ant-modal-content:visible, .ant-drawer-body:visible',
    )
    .all()) {
    await expect
      .poll(() => pane.evaluate((el) => el.scrollWidth - el.clientWidth))
      .toBeLessThanOrEqual(0);
  }
}

async function touchBox(button: Locator) {
  await expect(button).toBeInViewport({ ratio: 1 });
  const box = await button.boundingBox();
  if (!box) throw new Error('未找到按钮的可点击区域');
  expect(box.height).toBeGreaterThanOrEqual(44);
  return box;
}

for (const viewport of viewports) {
  const mobile = viewport.width < 768;
  test.describe(`${viewport.width}px 触屏`, () => {
    test.use({ viewport, hasTouch: true, locale: 'zh-CN' });

    test('登录进入首页，检查快捷操作与统计，再打开工作区', async ({ page }) => {
      await page.goto('/admin/user/login?redirect=/home');
      const login = page.getByTestId('auth-card-login');
      await login.getByLabel('用户名').fill('tester');
      await login.getByLabel('密码', { exact: true }).fill('layout-test');
      await expect(page.getByTestId('qr-login-switch-btn')).toBeInViewport();
      await expectFits(page);
      const submit = login.getByRole('button', { name: '进入工作台' });
      await touchBox(submit);
      await submit.tap();
      const home = page.getByTestId('pudding-home');
      await expect(home.getByText('Pudding Core · 就绪')).toBeVisible();
      await expect(home.getByText('待我处理')).toBeVisible();
      const enter = home.getByRole('button', { name: '进入工作台' });
      const chat = home.getByRole('button', { name: '开始新对话' });
      await expect(enter).toBeVisible();
      await expect(chat).toBeVisible();
      if (mobile) {
        const a = await touchBox(enter);
        const b = await touchBox(chat);
        expect(Math.abs(a.width - b.width)).toBeLessThanOrEqual(1);
        expect(a.y).toBe(b.y);
        expect(a.x + a.width).toBeLessThanOrEqual(b.x);
        const cards = home.getByLabel('工作台概览').locator(':scope > div');
        await expect(cards).toHaveCount(3);
        await expect(cards.last()).toBeInViewport({ ratio: 1 });
        const rows = await cards.evaluateAll((els) =>
          els.map((el) => el.getBoundingClientRect().top),
        );
        expect(new Set(rows).size).toBe(1);
        await expect(page.getByTestId('frontend-version-badge')).toBeHidden();
      }
      await expectFits(page);
      await home.getByRole('button', { name: '查看全部' }).tap();
      await expect(page.getByRole('heading', { name: '工作区' })).toBeVisible();
    });

    test('管理导航、工作区筛选、详情和编辑表单', async ({ page }) => {
      await page.goto('/admin/workspace');
      const bar = page.locator('.pa-bar');
      await expect(bar.locator('.pa-location strong')).toHaveText('工作区管理');
      await expect(bar.getByLabel('用户菜单')).toBeInViewport({ ratio: 1 });
      await bar.getByRole('button', { name: '展开侧栏' }).tap();
      await expect(
        page.getByRole('navigation', { name: '管理导航' }),
      ).toBeVisible();
      await page.getByRole('button', { name: '收起侧栏' }).tap();
      await page.getByPlaceholder('搜索名称或工作区 ID').fill('研发');
      await expect(
        page.getByRole('button', { name: '新建工作区' }),
      ).toBeInViewport();
      const settings = page.getByRole('button', {
        name: mobile ? /设\s*置$/ : /设置 研发协作组/,
      });
      await expect(settings).toBeInViewport({ ratio: 1 });
      await expectFits(page);
      await settings.tap();
      const overview = page.locator('.ant-descriptions');
      await expect(overview).toContainText(workspace.projectBasePath);
      if (mobile)
        await expect(overview.locator('tr').first().locator('td')).toHaveCount(
          1,
        );
      await expectFits(page);
      const edit = page.getByRole('button', { name: '编辑设置' });
      await expect(edit).toBeInViewport({ ratio: 1 });
      await edit.tap();
      const modal = page.getByRole('dialog');
      await expect(modal.getByLabel('名称', { exact: true })).toHaveValue(
        workspace.name,
      );
      await expectFits(page);
      await modal.getByRole('button', { name: /取\s*消/ }).tap();
      await expect(modal).toBeHidden();
      await page.getByRole('tab', { name: /智能体列表/ }).tap();
      await expect(
        page.getByRole('button', { name: '新增智能体' }),
      ).toBeInViewport();
      await expect(
        page.getByRole('button', { name: '编辑智能体' }),
      ).toBeInViewport({ ratio: 1 });
      await expect(
        page.getByRole('button', { name: '删除智能体' }),
      ).toBeInViewport({ ratio: 1 });
      await expectFits(page);
    });

    test('用户管理工具栏可打开单列配置抽屉', async ({ page }) => {
      await page.goto('/admin/system-config/user-management');
      const create = page.getByRole('button', { name: '新建用户' });
      await expect(create).toBeInViewport({ ratio: 1 });
      await expectFits(page);
      await create.tap();
      const drawer = page.getByRole('dialog');
      await expect(
        drawer.getByRole('button', { name: /保\s*存/ }),
      ).toBeInViewport({ ratio: 1 });
      await expect(
        drawer.getByRole('button', { name: /取\s*消/ }),
      ).toBeInViewport({ ratio: 1 });
      await expectFits(page);
    });

    test('聊天可编辑草稿，手机可打开和关闭会话列表', async ({ page }) => {
      await page.goto('/admin/chat');
      const input = page.getByPlaceholder(/^输入消息/);
      await expect(input).toBeVisible();
      await input.fill('仅测试草稿');
      await expectFits(page);
      if (mobile) {
        await page.getByRole('button', { name: '展开会话列表' }).tap();
        await expect(page.getByText('历史会话')).toBeVisible();
        await page.getByRole('button', { name: '收起侧栏' }).tap();
        await expect(
          page.getByRole('button', { name: '展开会话列表' }),
        ).toBeVisible();
      }
      await expect(input).toHaveValue('仅测试草稿');
      await expectFits(page);
    });

    test('受限工作区可切换到有权限的工作流并返回对话', async ({ page }) => {
      await page.goto('/admin/workflows?workspace=blocked');
      const denied = page.getByTestId('workspace-access-denied');
      const enter = denied.getByRole('button', { name: '进入工作空间' });
      await expect(enter).toBeInViewport();
      if (mobile) await touchBox(enter);
      await expectFits(page);
      await enter.tap();
      const tasks = page.getByTestId('tasks-panel-column');
      await expect(tasks.getByText('还没有任务，创建第一条')).toBeVisible();
      await expectFits(page);
      await tasks.getByTestId('workflows-back-to-chat').tap();
      await expect(page).toHaveURL(/\/admin\/chat/);
    });

    test('暂无工作区时可刷新权限并进入工作流', async ({ page }) => {
      await page.route(
        '**/api/workspaces',
        (route) => route.fulfill({ json: [] }),
        { times: 1 },
      );
      await page.goto('/admin/workflows');
      const empty = page.getByTestId('workspace-access-empty');
      const refresh = empty.getByRole('button', { name: '刷新权限' });
      await expect(
        empty.getByRole('button', { name: /切换账号/ }),
      ).toBeInViewport();
      if (mobile) await touchBox(refresh);
      await expectFits(page);
      await refresh.tap();
      await expect(page.getByTestId('tasks-panel-column')).toBeVisible();
      await expectFits(page);
    });
  });
}

for (const width of [1024, 1440]) {
  test(`桌面工作区表格与无障碍操作 ${width}`, async ({ page }) => {
    await page.setViewportSize({ width, height: width === 1024 ? 768 : 900 });
    await page.goto('/admin/workspace');
    await expect(page.getByRole('heading', { name: '工作区' })).toBeVisible();
    await expect(
      page.getByRole('button', { name: '新建工作区' }),
    ).toBeVisible();
    await expect(page.getByPlaceholder('搜索名称或工作区 ID')).toBeVisible();
    await expect(
      page.getByRole('button', { name: /进入 研发协作组 对话/ }),
    ).toBeVisible();
    await expect(
      page.getByRole('button', { name: /删除 研发协作组/ }),
    ).toBeDisabled();
    await expectFits(page);
  });
}
