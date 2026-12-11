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
    const expected = '布丁🍮-' + randomUUID().slice(0, 8).toUpperCase();
    const question = '这是 Studio 文本回执测试。请勿调用工具，只回复这一行原样文本：' + expected;
    const headers = { Authorization: 'Bearer ' + token };
    const agent = await page.request.get(new URL('/api/workspaces/' + encodeURIComponent(workspaceId) +
      '/agents/' + encodeURIComponent(agentId), origin).href, { headers });
    assert(agent.ok() && (await agent.json()).cliInstallationId, 'Select a CLI contact from the workspace sidebar.');
    const url = new URL('/admin/chat', origin);
    url.search = new URLSearchParams({ workspaceId, agentId });
    await page.addInitScript(value => localStorage.setItem('pudding_token', value), token);
    await page.goto(url.href);
    await page.getByTestId('chat-input').fill(question);
    const accepted = page.waitForResponse(r => new URL(r.url()).pathname.endsWith('/turns') &&
      r.request().method() === 'POST' && r.status() === 202);
    await page.getByTestId('chat-send').click();
    const submit = await accepted;
    const { turnIds } = await submit.json();
    assert.equal(turnIds.length, 1);
    await page.getByText(question, { exact: true }).waitFor();
    const session = new URL(submit.url()).pathname.split('/').at(-2);
    const deadline = Date.now() + 220000;
    let completed = false;
    do {
      const response = await page.request.get(new URL('/api/sessions/' + session + '/events?limit=200', origin).href, { headers });
      assert(response.ok());
      const ends = (await response.json()).events.filter(e => e.turnId === turnIds[0] &&
        ['turn.completed', 'turn.failed', 'turn.cancelled'].includes(e.type));
      if (ends.length) {
        assert.equal(ends.length, 1);
        assert.equal(ends[0].type, 'turn.completed', ends[0].payload?.errorCode);
        assert.equal(ends[0].payload.reply.trim(), expected);
        completed = true;
        break;
      }
      await delay(400);
    } while (Date.now() < deadline);
    assert(completed, name + ': timed out');
    for (const phase of ['live', 'replay']) {
      if (phase === 'replay') await page.reload();
      await page.getByText(expected, { exact: true }).waitFor();
      await page.getByText(question, { exact: true }).waitFor();
      assert.equal(await page.getByText(expected, { exact: true }).count(), 1);
      assert.equal(await page.getByText(question, { exact: true }).count(), 1);
      console.log(name + ' ' + phase + ': both Unicode messages are visible once.');
    }
  } finally { await page.close(); }
}

try {
  const results = await Promise.allSettled(agents.map(verify));
  for (const result of results) {
    if (result.status === 'rejected') { console.error(result.reason.message); process.exitCode = 1; }
  }
} finally { await browser.close(); }
