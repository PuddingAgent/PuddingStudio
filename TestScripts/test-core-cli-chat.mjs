import assert from 'node:assert/strict';
import { randomUUID } from 'node:crypto';
import { readFile, rename, writeFile } from 'node:fs/promises';
import { createRequire } from 'node:module';
import { join } from 'node:path';
import { setTimeout as delay } from 'node:timers/promises';
import { json as readJson } from 'node:stream/consumers';

const [base, data, node, codex] = process.argv.slice(2);
assert.equal(new URL(base).hostname, '127.0.0.1');
const local = process.argv.includes('--installed') ? await readJson(process.stdin) : null;
const approvalOnly = process.argv.includes('--codex-approval');
const workspace = local?.workspaceId ?? 'default';
if (local) assert.match(workspace, /^phase1-cli-[a-z0-9-]+$/);
const { chromium } = createRequire(new URL('../Source/PuddingPlatformAdmin/package.json', import.meta.url))('@playwright/test');
const browser = await chromium.launch({ channel: 'msedge', headless: true });
try {
  const ctx = await browser.newContext();
  let headers = {};
  async function post(route, body) {
    const r = await ctx.request.post(new URL(route, base).href, { headers, data: body });
    assert(r.ok(), route + ' HTTP ' + r.status());
    return r.json();
  }
  const actorId = local?.actorId ?? 'cli-operator';
  const { token } = local ?? await post('/api/bootstrap/complete', { admin: {
    userId: actorId, displayName: actorId, email: 'cli@example.test', password: randomUUID() + 'Az9',
  } });
  headers = { Authorization: 'Bearer ' + token };
  if (local) {
    const existing = await ctx.request.get(new URL('/api/workspaces/' + workspace, base).href, { headers });
    if (existing.status() === 404) await post('/api/workspaces', { workspaceId: workspace, teamId: local.teamId,
      name: 'Phase 1 · 本机 CLI 验收', companyAccessPolicy: 'None', teamAccessPolicy: 'None' });
    else assert(existing.ok());
  }
  await ctx.addInitScript(value => localStorage.setItem('pudding_token', value), token);
  const config = join(data, 'config', 'studio-cli.json');
  let before;
  try { before = await readFile(config, 'utf8'); }
  catch (e) { if (e.code !== 'ENOENT') throw e; }
  const previous = before ? JSON.parse(before.replace(/^\uFEFF/, '')) : [];
  const installs = [];
  for (const driver of ['codex', 'dsh', 'antigravity']) {
    const prior = previous.find(i => i.workspaceId === workspace && i.driver === driver && i.actorId === actorId);
    if (prior) {
      installs.push(approvalOnly && driver === 'codex' && !prior.tools?.includes('studio_turn_context')
        ? { ...prior, tools: [...(prior.tools ?? []), 'studio_turn_context'] } : prior);
      continue;
    }
    const { agentId } = await post('/api/workspaces/' + workspace + '/agents', { name: 'CLI ' + driver, isEnabled: true });
    assert(agentId);
    installs.push({ workspaceId: workspace, agentId, actorId, driver, node,
      executable: driver === 'codex' ? codex : null, desktopAccount: driver === 'dsh',
      ...(approvalOnly && driver === 'codex' ? {tools: ['studio_turn_context']} : {}) });
  }
  const additions = installs.filter(i => !previous.includes(i));
  if (additions.length) {
    const candidate = config + '.' + randomUUID() + '.new';
    const retained = previous.filter(old => !additions.some(i => i.workspaceId === old.workspaceId && i.agentId === old.agentId));
    await writeFile(candidate, JSON.stringify([...retained, ...additions], null, 2), { flag: 'wx' });
    assert.equal(await readFile(config, 'utf8').catch(e => { if (e.code !== 'ENOENT') throw e; }), before);
    await rename(candidate, config);
  }
  const selected = approvalOnly ? installs.filter(i => i.driver === 'codex') : installs;
  const outcomes = await Promise.allSettled(selected.map(async ({ driver, agentId }) => {
    const page = await ctx.newPage();
    try {
      const mark = randomUUID().slice(0, 8);
      const reply = 'OK-' + mark;
      const prompt = (approvalOnly ? 'Call the Studio tool studio_turn_context exactly once. Wait for its result, then reply. ' : '') +
        'Reply only with OK, a hyphen, and this suffix joined together: ' + mark;
      await page.goto(new URL('/admin/chat?workspaceId=' + workspace + '&agentId=' + encodeURIComponent(agentId), base).href);
      await page.getByTestId('chat-input').fill(prompt);
      const accepted = page.waitForResponse(r => r.request().method() === 'POST' && new URL(r.url()).pathname.endsWith('/turns'));
      await page.getByTestId('chat-send').click();
      const submit = await accepted;
      assert(submit.ok(), 'accept HTTP ' + submit.status());
      const { turnIds } = await submit.json();
      assert.equal(turnIds.length, 1);
      const session = new URL(submit.url()).pathname.split('/').at(-2);
      const url = new URL('/api/sessions/' + session + '/events?limit=200', base).href;
      const deadline = Date.now() + 230000;
      let terminal, approved = false;
      do {
        const res = await ctx.request.get(url, { headers });
        assert(res.ok());
        const { events } = await res.json();
        if (approvalOnly && !approved) {
          const pending = events.find(e => e.turnId === turnIds[0] && e.type === 'approval.requested');
          if (pending) {
            assert.equal(pending.payload.toolName, 'studio_turn_context');
            assert.equal(pending.payload.actorId, actorId);
            await post('/api/sessions/' + session + '/decide', { approvalId: pending.payload.approvalId, decision: 'allow_once' });
            approved = true;
          }
        }
        const ends = events.filter(e => e.turnId === turnIds[0] && ['turn.completed','turn.failed','turn.cancelled'].includes(e.type));
        assert(ends.length <= 1);
        terminal = ends[0];
        if (terminal) {
          assert.equal(terminal.type, 'turn.completed', driver + ' ' + (terminal.payload?.errorCode ?? terminal.type));
          assert.equal(terminal.payload.reply?.trim(), reply);
          assert(events.some(e => e.type === 'turn.started' && e.payload.executionProvider === 'cli:' + driver));
          if (approvalOnly) assert(approved && events.some(e => e.turnId === turnIds[0] &&
            e.type === 'cli.tool.decision' && e.payload.decision === 'allow_once'), 'missing real tool approval');
          break;
        }
        await delay(400);
      } while (Date.now() < deadline);
      assert(terminal, 'terminal timeout');
      await page.reload();
      await page.getByText(prompt, { exact: true }).first().waitFor();
      await page.getByText(reply, { exact: true }).first().waitFor();
      assert.equal(await page.getByText(reply, { exact: true }).count(), 1);
      console.log(driver + ' returned one real reply and replayed it once after reload.');
      if (approvalOnly) console.log('Verified a real Codex dynamic tool request, actor decision and completion.');
    } finally { await page.close(); }
  }));
  for (const [i, result] of outcomes.entries())
    if (result.status === 'rejected') console.error(selected[i].driver, result.reason.message);
  assert(outcomes.every(r => r.status === 'fulfilled'));
} finally { await browser.close(); }
