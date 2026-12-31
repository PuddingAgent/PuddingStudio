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
