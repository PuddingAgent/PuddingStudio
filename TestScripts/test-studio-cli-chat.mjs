// Run against explicitly selected Studio contacts. Read the Studio login token from stdin.
import assert from 'node:assert/strict';
import { randomUUID } from 'node:crypto';
import { createRequire } from 'node:module';
import { setTimeout as delay } from 'node:timers/promises';
const { chromium } = createRequire(new URL('../Source/PuddingPlatformAdmin/package.json', import.meta.url))('@playwright/test');

process.stdin.setEncoding('utf8');
let input = '';
for await (const chunk of process.stdin) input += chunk;
const { baseUrl, workspaceId, token, agents } = JSON.parse(input.replace(/^\uFEFF/, ''));
const origin = new URL(baseUrl);
assert.ok(['127.0.0.1', 'localhost', '[::1]'].includes(origin.hostname));
assert.ok(agents.length > 0);

const browser = await chromium.launch({ channel: 'msedge', headless: true });
async function verify({ name, agentId }) {
  const page = await browser.newPage();
  try {
    const expected = 'STUDIO-' + randomUUID().slice(0, 8).toUpperCase();
    const question = '这是 Studio 文本回执测试。请勿调用工具，只回复这一行原样文本：' + expected;
    const turns = '/api/workspaces/' + encodeURIComponent(workspaceId) + '/external-chats/' + encodeURIComponent(agentId) + '/turns';
    const url = new URL('/admin/chat', origin);
    url.search = new URLSearchParams({ workspaceId, externalChat: agentId });
    await page.addInitScript(value => localStorage.setItem('pudding_token', value), token);
    await page.goto(url.href);
    const drawer = page.getByRole('dialog', { name: '外部智能体对话' });
    await drawer.getByLabel('消息', { exact: true }).fill(question);
    const accepted = page.waitForResponse(r => new URL(r.url()).pathname === turns &&
      r.request().method() === 'POST' && r.status() === 202);
    await drawer.getByRole('button', { name: /发\s*送/ }).click();
    const { messageId } = await (await accepted).json();
    const deadline = Date.now() + 220000;
    let turn;
    do {
      const response = await page.request.get(new URL(turns, origin).href, { headers: { Authorization: 'Bearer ' + token } });
      assert.equal(response.status(), 200);
      turn = (await response.json()).items.find(t => t.messageId === messageId);
      if (turn && ['completed', 'failed', 'cancelled'].includes(turn.state)) break;
      await delay(800);
    } while (Date.now() < deadline);
    if (turn?.state === 'failed' && turn.reason) {
      const messageRow = drawer.getByRole('log').locator(':scope > div')
        .filter({ has: page.getByText(question, { exact: true }) });
      const reason = messageRow.getByText(turn.reason, { exact: true });
      await reason.waitFor();
      await page.reload();
      await drawer.getByRole('log').getByText(question, { exact: true }).waitFor();
      await reason.waitFor();
      throw new Error(name + ': CLI failed; receipt and reason persisted after reload (' + turn.reason + ').');
    }
    assert.equal(turn?.state, 'completed', name + ' terminal state: ' + turn?.state);
    assert.ok(turn.reply === expected, name + ' returned a different final answer (' + turn.reply?.length + ' characters)');
    await drawer.getByRole('log').getByText(expected, { exact: true }).waitFor();
    await page.reload();
    const history = drawer.getByRole('log');
    await history.getByText(expected, { exact: true }).waitFor();
    assert.equal(await history.getByText(question, { exact: true }).count(), 1);
    assert.equal(await history.getByText(expected, { exact: true }).count(), 1);
    console.log(name + ': accepted, real CLI reply matched, refreshed history contains one turn.');
  } finally { await page.close(); }
}

try {
  const results = await Promise.allSettled(agents.map(verify));
  for (const result of results) {
    if (result.status === 'rejected') { console.error(result.reason.message); process.exitCode = 1; }
  }
} finally { await browser.close(); }
