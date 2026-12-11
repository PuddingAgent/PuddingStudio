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
  const [installs, templates] = await Promise.all([get(base + '/cli-installations'), get('/api/global-agent-templates?enabledOnly=true')]);
  const install = installs.find(i => i.driver === 'dsh');
  const role = templates.find(t => t.templateId === 'general-assistant' && t.isEnabled);
  assert(install && role, 'Expected the authorized DSH installation and general-assistant template');
  await page.goto(new URL('/admin/chat?workspaceId=' + workspaceId, baseUrl).href);
  const badge = await page.getByTestId('frontend-version-badge').innerText();
  console.log(badge);
  const nav = page.getByRole('navigation', { name: '智能体通讯录' });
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
    await choose('角色模板', role.name);
    if (kind === 'cli') {
      await choose('执行方式', '已授权的 CLI 安装');
      await choose('CLI 安装', install.name);
    }
    await page.getByLabel('名称', { exact: true }).fill(name);
    await page.getByLabel('职责描述', { exact: true }).fill('验证主会话绑定');
    const created = page.waitForResponse(r => new URL(r.url()).pathname === base && r.request().method() === 'POST');
    const main = mainResponse(b => b.workspaceId === workspaceId && !agents.some(a => a.agentId === b.principalId));
    await page.getByRole('button', { name: '创建并进入对话' }).click();
    const response = await created;
    assert.equal(response.status(), 201);
    const agent = await response.json();
    assert.equal(agent.sourceTemplateId, 'global:' + role.templateId);
    assert.equal(agent.cliInstallationId ?? null, kind === 'cli' ? install.installationId : null);
    const opened = await main;
    assert.equal(opened.request().postDataJSON().principalId, agent.agentId);
    const session = (await opened.json()).sessionId;
    assert(session);
    await nav.getByRole('button', { name: new RegExp(name + ' 当前') }).waitFor();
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
  console.log('PASS same form, same role, two distinct main Chats, both reopened from the same sidebar after reload');
} finally { await browser.close(); }
