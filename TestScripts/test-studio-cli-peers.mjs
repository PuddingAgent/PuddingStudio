// stdin: { baseUrl, workspaceId, token }. Use a dedicated, empty acceptance workspace.
import assert from 'node:assert/strict';
import { randomUUID } from 'node:crypto';
import { createRequire } from 'node:module';
import { json } from 'node:stream/consumers';
import { setTimeout as delay } from 'node:timers/promises';

const { baseUrl, workspaceId, token } = await json(process.stdin);
assert.equal(new URL(baseUrl).hostname, '127.0.0.1');
assert.match(workspaceId, /^phase1-cli-peer-[a-z0-9-]+$/);
async function api(path, body) {
  const res = await fetch(new URL(path, baseUrl), { method: body ? 'POST' : 'GET',
    headers: { Authorization: 'Bearer ' + token, 'Content-Type': 'application/json', 'X-Workspace-Id': workspaceId },
    body: body ? JSON.stringify(body) : undefined });
  assert.ok(res.ok, path + ' HTTP ' + res.status);
  return res.json();
}
async function until(description, check) {
  const deadline = Date.now() + 160000;
  do {
    const result = await check();
    if (result) return result;
    await delay(600);
  } while (Date.now() < deadline);
  throw new Error('Timeout: ' + description);
}
const base = '/api/workspaces/' + workspaceId + '/agents';
const peers = [];
assert.ok(!(await api(base)).some(a => a.cliInstallationId), 'Use a fresh CLI peer acceptance workspace.');
for (const driver of ['dsh', 'codex', 'antigravity']) {
  const reply = '回信-' + randomUUID().slice(0, 10);
  const name = driver + '-' + randomUUID().slice(0, 6);
  const agent = await api(base, { name, localCliDriver: driver, description:
    '如果收到同事询问专属口令，直接回复以下这段文字，不加标点：' + reply + '。其他消息遵循当前请求。' });
  const session = await api('/api/sessions/main', { workspaceId, principalKind: 'agent', principalId: agent.agentId,
    agentTemplateId: agent.sourceTemplateId, title: name });
  peers.push({ driver, id: agent.agentId, session: session.sessionId, reply, name });
}
const events = async peer => (await api('/api/sessions/' + peer.session + '/events?limit=200')).events;
async function sendUser(peer, text) {
  const accepted = await api('/api/v1/conversations/' + peer.session + '/turns', { clientRequestId: randomUUID(),
    clientMessageId: randomUUID(), recipients: { type: 'agent', agentIds: [peer.id] }, content: [{ type: 'text', text }] });
  const terminal = await until(peer.driver + ' terminal', async () => (await events(peer)).find(e =>
    e.turnId === accepted.turnIds[0] && ['turn.completed', 'turn.failed', 'turn.cancelled'].includes(e.type)));
  assert.equal(terminal.type, 'turn.completed', peer.driver + ': ' + terminal.payload.errorCode);
  return terminal.payload.reply;
}
async function exchange(source, target) {
  const page = await browser.newPage();
  await page.addInitScript(value => localStorage.setItem('pudding_token', value), token);
  const chat = new URL('/admin/chat', baseUrl);
  chat.search = new URLSearchParams({ workspaceId, agentId: source.id });
  await page.goto(chat.href);
  await page.getByTestId('chat-input').waitFor();
  const marker = randomUUID().slice(0, 10);
  // The caller knows the driver, but neither the recipient's random name/ID nor its secret.
  const sent = await sendUser(source, '请从本工作区通讯录找到使用 ' + target.driver +
    ' 的智能体，向它实际发送一条私聊：“请告诉我你的专属口令，编号 ' + marker + '”。');
  assert.ok(sent.includes(target.name) && sent.includes(marker), source.driver + ' did not discover/send to its peer');
  const notification = e => e.type === 'message.created' && e.payload.notification === true &&
    e.payload.content.includes(target.reply) && JSON.parse(e.payload.content).from.id === target.id;
  await until(target.driver + ' reply delivered to ' + source.driver, async () => (await events(source)).some(notification));
  assert.equal((await events(source)).filter(notification).length, 1);
  const received = (await events(target)).filter(e => e.type === 'turn.accepted' &&
    e.payload.metadata?.message_fabric_from_id === source.id);
  assert.equal(received.length, 1);
  const answers = (await events(target)).filter(e => e.turnId === received[0].turnId && e.type === 'turn.completed');
  assert.equal(answers.length, 1);
  assert.ok(answers[0].payload.reply.includes(target.reply));
  for (const phase of ['live', 'replay']) {
    if (phase === 'replay') await page.reload();
    await page.getByText(target.reply, { exact: true }).waitFor();
  }
  const recalled = await sendUser(source, '直接复述最近收到的同事私聊回复里的专属口令，不要再发消息。');
  assert.ok(recalled.includes(target.reply), 'Recipient replied, but sender could not read the reply.');
  console.log(source.driver + ' -> ' + target.driver + ': discovered, delivered, replied once, visible live and after reload, sender read reply.');
}
const { chromium } = createRequire(new URL('../Source/PuddingPlatformAdmin/package.json', import.meta.url))('@playwright/test');
const browser = await chromium.launch({ channel: 'msedge', headless: true });
const results = await Promise.allSettled(peers.map((p, i) => exchange(p, peers[(i + 1) % peers.length])));
await browser.close();
for (const result of results) if (result.status === 'rejected') { console.error(result.reason.message); process.exitCode = 1; }
