// stdin: { baseUrl, workspaceId, token }. Creates two contacts in the supplied Phase 1 acceptance workspace.
import assert from 'node:assert/strict';
import { randomUUID } from 'node:crypto';
import { createRequire } from 'node:module';
import { json } from 'node:stream/consumers';

const { baseUrl, workspaceId, token } = await json(process.stdin);
assert.equal(new URL(baseUrl).hostname, '127.0.0.1');
assert.match(workspaceId, /^phase1-cli-[a-z0-9-]+$/);
const { chromium } = createRequire(new URL('../Source/PuddingPlatformAdmin/package.json', import.meta.url))('@playwright/test');
const browser = await chromium.launch({ channel: 'msedge', headless: true });
try {
  const ctx = await browser.newContext({ viewport: { width: 1440, height: 980 } });
  await ctx.addInitScript(value => localStorage.setItem('pudding_token', value), token);
  const page = await ctx.newPage();
  const base = '/api/workspaces/' + encodeURIComponent(workspaceId) + '/agents';
  async function get(path) {
    const result = await ctx.request.get(new URL(path, baseUrl).href, { headers: { Authorization: 'Bearer ' + token } });
    assert(result.ok(), path + ' HTTP ' + result.status());
    return result.json();
  }
  const [installs, templates] = await Promise.all([get('/api/studio/cli-discovery?workspaceId=' + workspaceId), get('/api/global-agent-templates?enabledOnly=true')]);
  const install = installs.find(i => i.driver === 'dsh');
  const role = templates.find(t => t.templateId === 'general-assistant' && t.isEnabled);
  assert(install && role, 'Expected the DSH driver and general-assistant template');
  await page.goto(new URL('/admin/chat?workspaceId=' + workspaceId, baseUrl).href);
  const badge = await page.getByTestId('frontend-version-badge').innerText();
  console.log(badge);
  const nav = page.getByRole('navigation', { name: '智能体通讯录' });
  assert.equal(await page.getByRole('button', { name: '外部智能体对话' }).count(), 0);
  assert.equal(await nav.getByRole('button', { name: /渠道会话/ }).getAttribute('aria-expanded'), 'false');
  const agents = [];
  async function choose(label, text) {
    await page.locator('.ant-select').filter({ has: page.getByRole('combobox', { name: new RegExp(label + '$') }) }).click();
    await page.locator('.ant-select-dropdown:visible').getByText(text, { exact: true }).click();
  }
  function mainResponse(match) {
    return page.waitForResponse(r => r.request().method() === 'POST' && new URL(r.url()).pathname === '/api/sessions/main' &&
      match(r.request().postDataJSON()));
  }
  for (const kind of ['builtin', 'cli']) {
    const name = '统一创建 ' + kind + ' ' + randomUUID().slice(0, 8);
    await page.getByRole('button', { name: '新建智能体', exact: true }).click();
    const contrast = await page.locator('.ant-segmented-item-selected .ant-segmented-item-label').evaluate(label => {
      const luminance = css => {
        const [r, g, b] = css.match(/[\d.]+/g).slice(0, 3).map(Number).map(n => n / 255)
          .map(n => n <= 0.04045 ? n / 12.92 : ((n + 0.055) / 1.055) ** 2.4);
        return .2126 * r + .7152 * g + .0722 * b;
      };
      const fg = luminance(getComputedStyle(label).color);
      let bg = 1;
      for (let node = label; node; node = node.parentElement) {
        const css = getComputedStyle(node).backgroundColor;
        if (css !== 'rgba(0, 0, 0, 0)' && css !== 'transparent') { bg = luminance(css); break; }
      }
      return (Math.max(bg, fg) + .05) / (Math.min(bg, fg) + .05);
    });
    assert(contrast >= 4.5, 'Selected source contrast ' + contrast);
    await choose('角色模板', role.name);
    if (kind === 'cli') {
      await page.getByText('外部 CLI 工具', { exact: true }).click();
      const card = page.getByRole('button', { name: /DSH/ });
      await card.click();
      assert.equal(await page.getByLabel('名称', { exact: true }).inputValue(), 'DSH 助手');
    }
    await page.getByLabel('名称', { exact: true }).fill(name);
    const created = page.waitForResponse(r => new URL(r.url()).pathname === base && r.request().method() === 'POST');
    const main = mainResponse(b => b.workspaceId === workspaceId && !agents.some(a => a.agentId === b.principalId));
    await page.getByRole('button', { name: '创建并开始对话' }).click();
    const response = await created;
    assert.equal(response.status(), 201);
    const agent = await response.json();
    assert.equal(agent.sourceTemplateId, 'global:' + role.templateId);
    assert.equal(agent.cliDriver ?? null, kind === 'cli' ? 'dsh' : null);
    if (kind === 'cli') assert(agent.cliInstallationId);
    const opened = await main;
    assert.equal(opened.request().postDataJSON().principalId, agent.agentId);
    const session = (await opened.json()).sessionId;
    assert(session);
    await nav.getByRole('button', { name: new RegExp(name + ' 当前') }).waitFor();
    assert((await nav.getByRole('button', { name: new RegExp(name + ' 当前') }).innerText()).includes(kind === 'cli' ? 'DSH' : 'API'));
    agents.push({ name, agentId: agent.agentId, session });
  }
  assert.notEqual(agents[0].session, agents[1].session);
  await page.reload();
  for (const agent of agents) {
    const main = mainResponse(b => b.principalId === agent.agentId);
    await nav.getByRole('button', { name: new RegExp(agent.name) }).click();
    assert.equal((await (await main).json()).sessionId, agent.session);
    await nav.getByRole('button', { name: new RegExp(agent.name + ' 当前') }).waitFor();
    await page.getByTestId('chat-input').waitFor();
    assert.equal(new URL(page.url()).searchParams.get('agentId'), agent.agentId);
    assert.equal((await get(base + '/' + agent.agentId)).mainSessionId, agent.session);
  }
  const oldLink = new URL('/admin/chat', baseUrl);
  oldLink.search = new URLSearchParams({ workspaceId, externalChat: agents[1].agentId });
  await page.goto(oldLink.href);
  await page.waitForURL(url => !url.searchParams.has('externalChat') && url.searchParams.get('agentId') === agents[1].agentId);
  await nav.getByRole('button', { name: new RegExp(agents[1].name + ' 当前') }).waitFor();
  console.log('PASS same form, same role, two distinct main Chats, both reopened from the same sidebar after reload');
} finally { await browser.close(); }
