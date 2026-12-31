import { expect, test, type Locator, type Page } from '@playwright/test';
import path from 'node:path';
import { version } from '../package.json';
import { contrast } from '../tests/contrast';
import { mockWorkspace } from './mockWorkspace';

const dist = path.resolve(
  __dirname,
  '..',
  process.env.PUDDING_ADMIN_OUTPUT_PATH || 'dist',
);
const masks = '.ant-modal-mask:visible, .ant-drawer-mask:visible';

// Playwright serves the production bundle directly. No Core, external network,
// dev server or real browser profile participates in this check.
async function openSite(page: Page, theme: 'light' | 'dark') {
  await page.route('**/*', async (route) => {
    const request = route.request();
    const { origin, pathname } = new URL(request.url());
    if (origin !== 'http://localhost' || !pathname.startsWith('/admin/'))
      return route.abort();
    const file =
      request.resourceType() === 'document'
        ? 'index.html'
        : decodeURIComponent(pathname.slice('/admin/'.length));
    const target = path.resolve(dist, file);
    if (!target.startsWith(dist + path.sep)) return route.abort();
    await route.fulfill({ path: target });
  });
  await mockWorkspace(page);
  await page.addInitScript((mode) => {
    localStorage.setItem('pudding_admin_theme_mode', mode);
  }, theme);
}

function watchErrors(page: Page) {
  const errors: string[] = [];
  page.on('pageerror', (error) => errors.push(error.message));
  page.on('console', (message) => {
    if (message.type() === 'error') errors.push(message.text());
  });
  return errors;
}

async function readable(locator: Locator) {
  const [fg, bg] = await locator.evaluate((element) => {
    const text = getComputedStyle(element).color;
    for (let el: Element | null = element; el; el = el.parentElement) {
      const background = getComputedStyle(el).backgroundColor;
      if (background !== 'rgba(0, 0, 0, 0)') return [text, background];
    }
    throw new Error('找不到文字所在的背景');
  });
  expect(contrast(fg, bg), fg + ' on ' + bg).toBeGreaterThanOrEqual(4.5);
}

// Check inner panes as well as the root. overflow:hidden on a parent can hide
// an unusable toolbar even when the document itself has no horizontal scroll.
async function layout(page: Page, panes: string, controls: Locator[]) {
  await page.evaluate(() => document.fonts.ready.then(() => undefined));
  await expect(page.locator(masks)).toHaveCount(0);
  await expect(page.getByRole('dialog')).toHaveCount(0);
  await expect(page.getByText(/连接中断，正在重连/)).toHaveCount(0);
  await expect
    .poll(() =>
      page
        .locator('html, body, ' + panes)
        .evaluateAll((items) =>
          items
            .filter((el) => el.scrollWidth > el.clientWidth + 1)
            .map((el) => [
              el.tagName,
              el.className,
              el.scrollWidth,
              el.clientWidth,
            ]),
        ),
    )
    .toEqual([]);
  for (const control of controls) {
    await expect(control).toBeInViewport({ ratio: 0.99 });
    await expect
      .poll(
        () =>
          control.evaluate((el) => {
            const box = el.getBoundingClientRect();
            const hit = document.elementFromPoint(
              box.x + box.width / 2,
              box.y + box.height / 2,
            );
            return (
              box.width >= 24 &&
              box.height >= 24 &&
              el.contains(hit) &&
              el.scrollWidth <= el.clientWidth + 1
            );
          }),
        { message: '关键操作被遮挡、挤压或裁切 ' + control },
      )
      .toBe(true);
  }
}

for (const viewport of [
  { width: 1280, height: 720 },
  { width: 390, height: 844 },
]) {
  const mobile = viewport.width < 768;
  for (const theme of ['light', 'dark'] as const) {
    test.describe(viewport.width + ' ' + theme, () => {
      test.use({
        viewport,
        isMobile: mobile,
        hasTouch: mobile,
        colorScheme: theme,
      });
      let errors: string[];
      test.beforeEach(async ({ page }) => {
        errors = watchErrors(page);
        await openSite(page, theme);
      });
      test.afterEach(async ({ page }) => {
        await expect(page.locator('html')).toHaveAttribute(
          'data-pudding-theme',
          theme,
        );
        expect(errors).toEqual([]);
      });

      test('首页', async ({ page }) => {
        await page.goto('/admin/home');
        const home = page.getByTestId('pudding-home');
        await expect(home.getByText('Pudding Core · 就绪')).toBeVisible();
        await expect(home.getByText('待我处理')).toBeVisible();
        const enter = home.getByRole('button', { name: '进入工作台' });
        const chat = home.getByRole('button', { name: '开始新对话' });
        await layout(page, '.pa-content, [data-testid="pudding-home"]', [
          enter,
          chat,
        ]);
        await readable(home.locator('#home-title + p'));
        await readable(home.getByText('默认', { exact: true }));
        await readable(home.getByText('可管理', { exact: true }));
        await readable(home.getByText(/3 位成员/));
        await readable(enter);
        await readable(chat);
        if (!mobile) {
          await enter.hover();
          await readable(enter);
        }
        const badge = page.getByTestId('frontend-version-badge');
        await expect(badge).toContainText(
          'v' + version + (process.env.CI ? ' · ' : ''),
        );
        if (!mobile) console.log(await badge.innerText());
      });

      });

import { expect, test, type Locator, type Page } from '@playwright/test';
import path from 'node:path';
import { version } from '../package.json';
import { contrast } from '../tests/contrast';
import { mockWorkspace } from './mockWorkspace';

const dist = path.resolve(
  __dirname,
  '..',
  process.env.PUDDING_ADMIN_OUTPUT_PATH || 'dist',
);
const masks = '.ant-modal-mask:visible, .ant-drawer-mask:visible';

// Playwright serves the production bundle directly. No Core, external network,
// dev server or real browser profile participates in this check.
async function openSite(page: Page, theme: 'light' | 'dark') {
  await page.route('**/*', async (route) => {
    const request = route.request();
    const { origin, pathname } = new URL(request.url());
    if (origin !== 'http://localhost' || !pathname.startsWith('/admin/'))
      return route.abort();
    const file =
      request.resourceType() === 'document'
        ? 'index.html'
        : decodeURIComponent(pathname.slice('/admin/'.length));
    const target = path.resolve(dist, file);
    if (!target.startsWith(dist + path.sep)) return route.abort();
    await route.fulfill({ path: target });
  });
  await mockWorkspace(page);
  await page.addInitScript((mode) => {
    localStorage.setItem('pudding_admin_theme_mode', mode);
  }, theme);
}

function watchErrors(page: Page) {
  const errors: string[] = [];
  page.on('pageerror', (error) => errors.push(error.message));
  page.on('console', (message) => {
    if (message.type() === 'error') errors.push(message.text());
  });
  return errors;
}

async function readable(locator: Locator) {
  const [fg, bg] = await locator.evaluate((element) => {
    const text = getComputedStyle(element).color;
    for (let el: Element | null = element; el; el = el.parentElement) {
      const background = getComputedStyle(el).backgroundColor;
      if (background !== 'rgba(0, 0, 0, 0)') return [text, background];
    }
    throw new Error('找不到文字所在的背景');
  });
  expect(contrast(fg, bg), fg + ' on ' + bg).toBeGreaterThanOrEqual(4.5);
}

// Check inner panes as well as the root. overflow:hidden on a parent can hide
// an unusable toolbar even when the document itself has no horizontal scroll.
async function layout(page: Page, panes: string, controls: Locator[]) {
  await page.evaluate(() => document.fonts.ready.then(() => undefined));
  await expect(page.locator(masks)).toHaveCount(0);
  await expect(page.getByRole('dialog')).toHaveCount(0);
  await expect(page.getByText(/连接中断，正在重连/)).toHaveCount(0);
  await expect
    .poll(() =>
      page
        .locator('html, body, ' + panes)
        .evaluateAll((items) =>
          items
            .filter((el) => el.scrollWidth > el.clientWidth + 1)
            .map((el) => [
              el.tagName,
              el.className,
              el.scrollWidth,
              el.clientWidth,
            ]),
        ),
    )
    .toEqual([]);
  for (const control of controls) {
    await expect(control).toBeInViewport({ ratio: 0.99 });
    await expect
      .poll(
        () =>
          control.evaluate((el) => {
            const box = el.getBoundingClientRect();
            const hit = document.elementFromPoint(
              box.x + box.width / 2,
              box.y + box.height / 2,
            );
            return (
              box.width >= 24 &&
              box.height >= 24 &&
              el.contains(hit) &&
              el.scrollWidth <= el.clientWidth + 1
            );
          }),
        { message: '关键操作被遮挡、挤压或裁切 ' + control },
      )
      .toBe(true);
  }
}

for (const viewport of [
  { width: 1280, height: 720 },
  { width: 390, height: 844 },
]) {
  const mobile = viewport.width < 768;
  for (const theme of ['light', 'dark'] as const) {
    test.describe(viewport.width + ' ' + theme, () => {
      test.use({
        viewport,
        isMobile: mobile,
        hasTouch: mobile,
        colorScheme: theme,
      });
      let errors: string[];
      test.beforeEach(async ({ page }) => {
        errors = watchErrors(page);
        await openSite(page, theme);
      });
      test.afterEach(async ({ page }) => {
        await expect(page.locator('html')).toHaveAttribute(
          'data-pudding-theme',
          theme,
        );
        expect(errors).toEqual([]);
      });

      test('首页', async ({ page }) => {
        await page.goto('/admin/home');
        const home = page.getByTestId('pudding-home');
        await expect(home.getByText('Pudding Core · 就绪')).toBeVisible();
        await expect(home.getByText('待我处理')).toBeVisible();
        const enter = home.getByRole('button', { name: '进入工作台' });
        const chat = home.getByRole('button', { name: '开始新对话' });
        await layout(page, '.pa-content, [data-testid="pudding-home"]', [
          enter,
          chat,
        ]);
        await readable(home.locator('#home-title + p'));
        await readable(home.getByText('默认', { exact: true }));
        await readable(home.getByText('可管理', { exact: true }));
        await readable(home.getByText(/3 位成员/));
        await readable(enter);
        await readable(chat);
        if (!mobile) {
          await enter.hover();
          await readable(enter);
        }
        const badge = page.getByTestId('frontend-version-badge');
        await expect(badge).toContainText(
          'v' + version + (process.env.CI ? ' · ' : ''),
        );
        if (!mobile) console.log(await badge.innerText());
      });

      test('存储管理预演与回收', async ({ page }) => {
        const unit = 1024 ** 3;
        const targetId = 'runtime.cli-session-bindings';
        const displayName = '过期临时会话目录';
        const now = Date.now();
        const stamp = (offset: number) => new Date(now + offset).toISOString();
        let submitted = 0;
        let refreshed = false;
        const target = { targetId, displayName, catalogVersion: 3, safetyLevel: 0,
          manualCleanupAllowed: true, protected: false };
        await page.route('**/api/admin/storage/**', async route => {
          const request = route.request();
          const key = new URL(request.url()).pathname.slice('/api/admin/storage/'.length);
          const runtime = { key: 'runtime', displayName: '运行时文件', bytes: (refreshed ? 4 : 6) * unit, files: 20,
            topEntries: [{ name: 'cli-session-bindings', isDirectory: true, bytes: 4 * unit, files: 12 }] };
          const replies: Record<string, unknown> = {
            'overview': { revision: refreshed ? 2 : 1, databases: [], classes: [], warnings: [],
              diskUsage: { directories: [
                { key: 'databases', displayName: '数据库目录', bytes: 10 * unit, files: 6 },
                runtime, { key: 'other', displayName: '其他文件', bytes: unit, files: 3 },
              ], measuredAtUtc: stamp(refreshed ? 1000 : -1000), isPartial: false } },
            'data-classes': [target, { ...target, targetId: 'output', safetyLevel: 3, displayName: '交付物' }],
            'retention-policy': { targets: [], warnings: [] },
            'cleanup/previews': { previewId: 'preview', catalogVersion: 3, cutoffUtc: stamp(-86400000),
              expiresAtUtc: stamp(600000), hasCandidates: true, warnings: [],
              targets: [{ targetId, displayName, actionSummary: '跳过使用中的目录', estimatedCandidateRows: 2, estimatedBytes: 2 * unit }] },
            'cleanup/jobs': submitted ? [{ jobId: 'job', status: 5, targetIds: [targetId],
              trigger: 'manual', finishedAtUtc: stamp(0), warnings: [],
              progress: { discoveredRows: 2, processedRows: 2, deletedFileBytes: 2 * unit, deletedFiles: 2 } }] : [],
            'cleanup/jobs/job/events': [{ kind: 'storage.maintenance.completed', timestampUtc: stamp(0) }],
            'inventory/refresh': { snapshotRevision: 1 },
          };
          if (key === 'cleanup/previews') expect(request.postDataJSON().targetIds).toEqual([targetId]);
          if (key === 'cleanup/jobs' && request.method() === 'POST') {
            expect(request.postDataJSON()).toEqual({ previewId: 'preview', requestId: 'web-preview' });
            submitted++;
            return route.fulfill({ status: 202, json: { jobId: 'job' } });
          }
          if (key === 'inventory/refresh') refreshed = true;
          return route.fulfill({ json: replies[key] ?? [] });
        });
        await page.goto('/admin/storage');
        const panel = page.getByTestId('directory-breakdown');
        await expect(panel.getByText(/超过 15 GiB/)).toBeVisible();
        await panel.getByRole('button', { name: /运行时文件/ }).click();
        await expect(panel.getByText(/cli-session-bindings/)).toBeVisible();
        await readable(panel.getByText('目录占用分布'));
        await layout(page, '[data-testid="directory-breakdown"]', []);
        await page.getByText('预览临时目录').click();
        const modal = page.getByRole('dialog');
        const next = modal.getByRole('button', { name: '核对并继续' });
        await expect(next).toBeDisabled();
        await modal.getByRole('checkbox').check();
        await next.click();
        expect(submitted).toBe(0);
        await modal.getByRole('button', { name: '确认执行' }).click();
        await expect(page.getByText(/净减少 2.0 GB/)).toBeVisible();
        expect(submitted).toBe(1);
        await page.getByText('查看审计记录').click();
        await expect(modal.getByText(/已完成/)).toBeVisible();
        await modal.getByRole('button', { name: /关.*闭/ }).last().click();
        await layout(page, '[data-testid="storage-tab-cleanup"]', []);
      });

      if (!mobile) test('项目上下文归档与保存', async ({ page }) => {
        const profile = { version: 3, introduction: '研发协作', milestone: '验证新版本',
          commands: 'dotnet test', restrictions: '保护用户数据', sources: [{ path: 'Docs/README.md', archived: false }] };
        let saved = false;
        await page.route('**/api/workspaces/default/project-context', async route => {
          if (route.request().method() === 'PUT') {
            const next = route.request().postDataJSON();
            expect(next.version).toEqual(3);
            expect(next.sources).toEqual([{ path: 'Docs/README.md', archived: true }]);
            saved = true;
          }
          await route.fulfill({ json: { profile: saved ? { ...profile, version: 4,
            sources: [{ path: 'Docs/README.md', archived: true }] } : profile, documents: [
              { path: 'Docs/README.md', state: saved ? 'archived' : 'active', revision: '6f1c9834', summary: '当前项目规范' },
            ] } });
        });
        await page.goto('/admin/chat');
        await page.getByRole('button', { name: '工作区设置', exact: true }).click();
        await page.getByRole('button', { name: '项目上下文' }).click();
        await expect(page.getByLabel('当前阶段目标')).toHaveValue('验证新版本');
        await expect(page.getByText('6f1c9834')).toBeVisible();
        await page.getByRole('button', { name: /^归\s*档$/ }).click();
        await page.getByRole('button', { name: '保存项目资料' }).click();
        await expect(page.getByText('已保存，新派单将使用最新资料。')).toBeVisible();
        expect(saved).toBe(true);
      });

      if (!mobile) test('协作剧本预览', async ({ page }) => {
        await page.route('**/pipelines/definitions?includePlaybooks=true', route => route.fulfill({ json:
          ['单兵直达', '规划 → 实施 → 独立验收', '总控拆卡 → 并行 → 汇合'].map((title, i) => ({
            graphId: 'pudding-playbook-' + ['direct', 'review', 'parallel'][i], title,
            objective: ['一个人完成小改动与自测，交给你确认。', '先确认方案，再由不同的智能体实施和复核，最后由你决定是否通过。',
              '总控划分写入范围，两个智能体隔离执行，汇总两份交付后由你确认。'][i],
            document: {
              nodes: [['实施与自测'], ['规划', '实施', '独立验收'], ['总控拆卡', '实现', '测试', '总控汇合']][i]
                .map((label, n) => ({ nodeId: String(n), title: label, objective: '核对变更' })),
              edges: [[], [[0, 1], [1, 2]], [[0, 1], [0, 2], [1, 3], [2, 3]]][i]
                .map(([from, to], n) => ({ edgeId: String(n), fromNodeId: String(from), toNodeId: String(to) })),
            },
          })),
        }));
        await page.goto('/admin/chat');
        await expect(page.getByText('Pudding 已就绪')).toBeVisible();
        await page.getByRole('button', { name: '更多', exact: true }).click();
        await page.getByRole('button', { name: '运行工作流', exact: true }).click();
        const group = page.getByLabel('内置协作剧本');
        await expect(group.getByRole('button')).toHaveCount(3);
        await group.getByRole('button', { name: /总控拆卡/ }).click();
        await expect(group.getByRole('button', { pressed: true })).toHaveCount(1);
        for (const label of ['总控拆卡', '实现', '测试', '总控汇合'])
          await expect(page.getByText(label, { exact: true }).first()).toBeVisible();
      });

      test('Chat 草稿', async ({ page }) => {
        await page.goto('/admin/chat');
        const input = page.getByPlaceholder(/^输入消息/);
        await input.fill('保留这条草稿');
        await expect(input).toHaveValue('保留这条草稿');
        const send = page.getByTestId('chat-send');
        await expect(send).toBeEnabled();
        await layout(
          page,
          '.ps-pages, .ps-body, [role=tabpanel]:visible, .ps-mobile-bottom-nav:visible',
          [input, send],
        );
        await readable(page.getByText('可以向本地智能体提问了'));
        const box = await input.boundingBox();
        expect(box?.width).toBeGreaterThanOrEqual(160);
      });

      test('任务列表和新建菜单', async ({ page }) => {
        await page.goto('/admin/workflows?workspace=default');
        const tasks = page.getByTestId('tasks-panel-column');
        await expect(tasks.getByText('还没有任务，创建第一条')).toBeVisible();
        const create = tasks.getByRole('button', { name: /新建 ▾/ });
        await layout(page, '[data-testid="tasks-panel-column"]', [
          tasks.getByTestId('workflows-back-to-chat'),
          create,
        ]);
        await readable(create);
        await readable(tasks.getByText('还没有任务，创建第一条'));
        if (!mobile) await readable(tasks.getByTestId('quick-bug-trigger'));
        await create.click();
        const menu = page.getByRole('menu');
        await expect(menu).toBeInViewport({ ratio: 0.99 });
        await menu.getByText('新建任务', { exact: true }).click();
        await expect(menu).toBeHidden();
        const title = page.getByPlaceholder('简洁明确地描述任务目标');
        await title.fill('仅测试草稿，不提交');
        await expect(page.locator(masks)).toHaveCount(1);
        const cancel = page
          .getByRole('dialog')
          .getByRole('button', { name: /取\s*消/ });
        await expect(cancel).toBeInViewport({ ratio: 0.99 });
        await cancel.click();
        const resume = page.getByRole('button', { name: '继续编辑' });
        await expect(resume).toBeInViewport({ ratio: 0.99 });
        await expect(page.locator(masks)).toHaveCount(1);
        await resume.click();
        await expect(title).toHaveValue('仅测试草稿，不提交');
        await cancel.click();
        await page.getByRole('button', { name: '放弃修改' }).click();
        await layout(page, '[data-testid="tasks-panel-column"]', [create]);
      });

      test('Git 控制台', async ({ page }) => {
        await page.goto('/admin/chat');
        await expect(page.getByPlaceholder(/^输入消息/)).toBeVisible();
        if (mobile) {
          await page.getByTestId('mobile-bottom-nav').getByText('更多').click();
          const more = page.getByRole('dialog');
          await expect(page.locator(masks)).toHaveCount(1);
          await expect(more).toHaveCount(1);
          await readable(more.getByRole('button', { name: '快速新建任务' }));
          await more.getByRole('button', { name: '文件' }).click();
          await expect(more).toBeHidden();
        } else {
          await page.getByRole('button', { name: '文件', exact: true }).click();
        }
        const drawer = page.getByTestId('file-drawer');
        await drawer.getByText('Git 仓库', { exact: true }).click();
        await expect(drawer.getByText(/工作区干净/)).toBeVisible();
        const nav = drawer.getByRole('navigation', { name: '仓库导航' });
        await expect(nav.getByRole('button')).toHaveCount(5);
        await readable(drawer.getByRole('button', { name: '查看提交历史' }));
        await layout(page, '.ps-files, .git-console, .git-nav, .git-header', [
          drawer.getByLabel('关闭文件抽屉'),
          ...(await nav.getByRole('button').all()),
        ]);
      });
    });
  }
}
