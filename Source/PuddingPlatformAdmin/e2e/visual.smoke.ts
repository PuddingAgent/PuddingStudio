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

      test('Chat 压缩日志', async ({ page }) => {
        const sourceId = 'source-' + 'x'.repeat(60);
        const session = '/api/sessions/' + sourceId + '/';
        const record = 'visual-compaction';
        const requests: URL[] = [];
        await page.route('**' + session + 'compaction-snapshot*', route => {
          requests.push(new URL(route.request().url()));
          return route.fulfill({ json: { stages: [
            { kind: 'summary_input', detail: { messages: [{ role: 'User', content: '整理之前的内容' }] } },
            { kind: 'generated', detail: { summary: '候选内容' } },
            { kind: 'outcome', detail: { applied: true, summaryMarkdown: '保存的摘要', beforeTokens: 1000, afterTokens: 160 } },
            { kind: 'handoff', detail: { nextSessionId: 'main-session' } },
            { kind: 'first_input', detail: {
              nextSessionId: 'main-session',
              messages: [{ role: 'System', content: '新会话首次请求' }],
              tools: [{ name: 'read_file', parameters: { type: 'object' } }],
            } },
          ] } });
        });
        const completed = {
          type: 'context.compaction.completed', eventId: 'visual-completed', conversationId: 'main-session', sequence: 1,
          payload: { compactionId: record, sourceSessionId: sourceId, newSessionId: 'main-session' },
        };
        await page.route('**/api/conversations/main-session/bootstrap*', route =>
          route.fulfill({ json: { snapshotCursor: 1, turns: [], lifecycleEvents: [completed] } }),
        );
        await page.goto('/admin/chat');
        const open = page.getByRole('button', { name: '查看压缩日志' });
        await expect(open).toBeVisible();
        await layout(page, '[data-testid="compaction-card"]', [open]);
        await readable(open);
        expect(requests).toHaveLength(0);
        await open.click();
        const drawer = page.getByRole('dialog');
        await expect(drawer.getByText(/未脱敏/)).toBeVisible();
        const source = drawer.getByText('整理之前的内容');
        await expect(source).toBeVisible();
        await readable(source);
        expect(requests[0].searchParams.get('workspaceId')).toBe('default');
        expect(requests[0].searchParams.get('compactionId')).toBe(record);
        if (mobile) await drawer.getByRole('tab', { name: '压缩输出' }).click();
        await expect(drawer.getByText('候选内容')).toBeVisible();
        await expect(drawer.getByText('保存的摘要')).toBeVisible();
        if (mobile) await drawer.getByRole('tab', { name: '首次输入' }).click();
        await expect(drawer.getByText('新会话首次请求')).toBeVisible();
        await drawer.getByText('工具定义（1）').click();
        await drawer.getByText('read_file').click();
        await expect(drawer.getByText(/"parameters"/)).toBeVisible();
        await expect(page.locator(masks)).toHaveCount(1);
        expect(await drawer.evaluate(el => el.scrollWidth <= el.clientWidth + 1)).toBe(true);
        await page.screenshot({ path: test.info().outputPath('compaction.png') });
        await page.keyboard.press('Escape');
        await expect(drawer).toHaveCount(0);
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

      test('Studio 任务创作台布局、草稿与沉浸编辑', async ({ page }) => {
        await page.goto('/admin/chat');
        await expect(page.getByPlaceholder(/^输入消息/)).toBeVisible();
        if (mobile) {
          await page.getByTestId('mobile-bottom-nav').getByText('更多').click();
          await page.getByRole('button', { name: '快速新建任务' }).click();
        } else {
          await page.getByRole('button', { name: '新建', exact: true }).click();
        }
        const workspace = page.locator('.task-editor-workspace:visible');
        const title = workspace.getByLabel('标题', { exact: true });
        const editor = workspace.locator('.pudding-md-editor:visible');
        const properties = workspace.locator('.te-properties');
        await title.fill('核对离线草稿');
        await expect(workspace.getByText(/已自动保存/)).toBeVisible();
        await expect(editor).toHaveAttribute('data-mode', mobile ? 'edit' : 'split');
        await expect(page.locator(masks)).toHaveCount(0);
        await readable(workspace.getByRole('button', { name: '保存待办' }));
        await expect(workspace.getByRole('textbox', { name: '描述' })).toBeEditable();
        await workspace.getByRole('button', { name: /验收标准/ }).click();
        await expect(workspace.getByRole('textbox', { name: '验收标准' })).toBeEditable();
        await expect.poll(() => workspace.evaluate(el => el.scrollWidth - el.clientWidth)).toBeLessThanOrEqual(1);
        if (mobile) {
          await expect(properties).toBeHidden();
          await workspace.getByRole('button', { name: '展开任务属性' }).click();
          await expect(properties).toBeVisible();
          await expect(properties.getByText('优先级')).toBeVisible();
        } else {
          await expect(page.locator('.ps-strip .ps-draft-dot')).toBeVisible();
          await readable(editor.getByRole('button', { name: '还没有内容，返回编辑' }));
          await expect(properties).toBeVisible();
          const width = await workspace.evaluate(el => el.clientWidth);
          expect((await properties.boundingBox())!.width / width).toBeCloseTo(0.32, 2);
          await page.keyboard.press('Control+Backslash');
          await expect(properties).toBeHidden();
          expect((await workspace.locator('.te-compose').boundingBox())!.width).toBeGreaterThan(width * 0.98);
          await page.keyboard.press('Control+Backslash');
          await expect(properties).toBeVisible();
        }
        await expect(title).toHaveValue('核对离线草稿');
        await page.getByRole('button', { name: /关闭 新建任务 · 核对离线草稿/ }).click();
        await page.getByRole('button', { name: '保留草稿关闭' }).click();
        await expect(workspace).toHaveCount(0);
        await page.reload();
        await page.getByRole('button', { name: /全部标签，隐藏/ }).click();
        await page.locator('.ps-tab-menu').getByText('新建任务 · 核对离线草稿').click();
        await expect(title).toHaveValue('核对离线草稿');
        await expect(workspace.getByText('已恢复未提交草稿')).toBeVisible();
      });

      if (!mobile) test('快速提 Bug 带图展开，讨论展开期间继续上传', async ({ page }) => {
        const api = '/api/workspaces/default';
        const task = { taskId: 'example', workspaceId: 'default', title: '图片复现', status: 'Backlog',
          priority: 'p1', version: 1, workItemKind: 'defect', defectSeverity: 'major', allowedTransitions: [],
          boardColumn: 'Backlog', executionWindow: 'inherit', executionView: { activeExecutions: [], isComplete: true } };
        let saved: { description?: string } = {};
        await page.route('**' + api + '/tasks', route => {
          saved = route.request().postDataJSON();
          return route.fulfill({ json: { ...task, ...saved } });
        });
        await page.route('**' + api + '/tasks/example', route => route.fulfill({ json: { ...task, ...saved } }));
        await page.route('**' + api + '/tasks/example/discussion*', route => route.fulfill({ json: { items: [] } }));
        await page.route('**' + api + '/tasks/example/deliverables*', route => route.fulfill({
          json: { checks: [], posts: [], assignments: [], requests: [], participants: 0 },
        }));
        let count = 0;
        let resume!: () => void;
        const delay = new Promise<void>(resolve => { resume = resolve; });
        const file = { name: 'image.png', mimeType: 'image/png', buffer: Buffer.from(
          'iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAQAAAC1HAwCAAAAC0lEQVR42mP8/x8AAwMCAO+jRZkAAAAASUVORK5CYII=', 'base64') };
        await page.route('**' + api + '/vision-artifacts', async route => {
          const n = ++count;
          if (n > 1) await delay;
          await route.fulfill({ json: { artifactId: 'vision-' + String(n).repeat(32) } });
        });
        await page.route('**' + api + '/vision-artifacts/*', route => route.fulfill({
          contentType: file.mimeType, body: file.buffer,
        }));
        await page.goto('/admin/chat');
        await page.getByRole('button', { name: '任务', exact: true }).click();
        await page.getByTestId('quick-bug-trigger').click();
        await page.getByLabel('Bug 标题').fill(task.title);
        await page.locator('.pudding-md-editor input[type=file]').setInputFiles(file);
        const expand = page.getByRole('button', { name: '在新标签页展开完整编辑' });
        await expect(expand).toBeEnabled();
        await expand.click();
        const workspace = page.locator('.task-editor-workspace:visible');
        await expect(workspace.getByLabel('标题', { exact: true })).toHaveValue(task.title);
        await expect(workspace.locator('.task-picture')).toHaveCount(1);
        await workspace.getByRole('button', { name: '保存待办' }).click();
        await page.getByRole('button', { name: '讨论', exact: true }).click();
        expect(saved.description).toContain('/vision-artifacts/vision-' + '1'.repeat(32));
        const composer = page.locator('.ps-write');
        const editor = composer.locator('.pudding-md-editor');
        await expect(editor).toHaveAttribute('data-compact', 'true');
        await editor.locator('input[type=file]').setInputFiles([file, file]);
        await expect(composer.getByRole('button', { name: /发\s*表/ })).toBeDisabled();
        await composer.getByRole('button', { name: '展开大编辑器' }).click();
        await expect(editor).toHaveAttribute('data-mode', 'split');
        await expect(composer).toBeInViewport({ ratio: 0.98 });
        await expect(composer.getByRole('button', { name: /发\s*表/ })).toBeInViewport();
        resume();
        await expect(editor.locator('.pudding-picture-grid .task-picture')).toHaveCount(2);
        await composer.getByRole('button', { name: '退出全屏' }).click();
        await expect(editor.locator('.pudding-picture-grid .task-picture')).toHaveCount(2);
        await editor.locator('.task-picture').first().click();
        await expect(page.getByLabel('下载原图')).toBeVisible();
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

      test('任务 Markdown 编辑、模板和图表预览', async ({ page }) => {
        await page.goto('/admin/workflows?workspace=default');
        await page.getByTestId('tasks-panel-column').getByRole('button', { name: /新建 ▾/ }).click();
        await page.getByRole('menu').getByText('新建任务', { exact: true }).click();
        const area = page.getByRole('textbox', { name: '描述', exact: true });
        await expect(area).toBeEditable();
        const editor = page.locator('.pudding-md-editor').filter({ has: area });
        await editor.getByRole('button', { name: '展开大编辑器' }).click();
        await expect(editor).toHaveAttribute('data-full', 'true');
        await expect.poll(() => editor.evaluate(el => el.getBoundingClientRect().width >= document.documentElement.clientWidth)).toBe(true);
        if (!mobile) await expect(editor).toHaveAttribute('data-mode', 'split');
        await area.click();
        await page.keyboard.type('/');
        await expect(page.getByText('流程图', { exact: true })).toBeVisible();
        await page.keyboard.press('Enter');
        await expect(area).toContainText('flowchart LR');
        if (mobile) {
          await editor.getByText('预览', { exact: true }).click();
        } else {
          const language = area.getByText('mermaid', { exact: true });
          await expect(language).toBeVisible();
          await readable(language);
        }
        const diagram = page.getByTestId('mermaid-block');
        await expect(diagram.locator('svg')).toBeVisible();
        await expect(diagram).toContainText('完成');
        await expect(diagram.locator('g.node')).toHaveCount(2);
        expect(await diagram.locator('svg').evaluate((svg) => {
          const frame = svg.getBoundingClientRect();
          return [...svg.querySelectorAll('g.node')].every(node => {
            const box = node.getBoundingClientRect();
            return box.left >= frame.left && box.top >= frame.top &&
              box.right <= frame.right && box.bottom <= frame.bottom;
          });
        })).toBe(true);
        await expect(page.locator('.pudding-md-editor[data-full=true]')).toBeInViewport({ ratio: 0.98 });
        await expect(page.locator('.pudding-md-editor[data-full=true] .pm-bar')).toBeInViewport({ ratio: 0.98 });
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
