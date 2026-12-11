// Input on stdin: {baseUrl, token, workspaceId, sender, target, secondName, deniedId}.
// Sends acceptance messages through the specified agents' existing main chats.
import assert from 'node:assert/strict';
import { randomUUID } from 'node:crypto';
import { json } from 'node:stream/consumers';
import { setTimeout as delay } from 'node:timers/promises';

const { baseUrl, token, workspaceId, sender, target, secondName, deniedId } = await json(process.stdin);
assert.equal(new URL(baseUrl).hostname, '127.0.0.1');
const marker = 'S3-' + randomUUID().slice(0, 8);
async function api(path, body) {
  const res = await fetch(new URL(path, baseUrl), { method: body ? 'POST' : 'GET',
    headers: { Authorization: 'Bearer ' + token, 'Content-Type': 'application/json', 'X-Workspace-Id': workspaceId },
    body: body ? JSON.stringify(body) : undefined });
  assert.ok(res.ok, path + ' HTTP ' + res.status);
  return res.json();
}
const agents = await api('/api/workspaces/' + encodeURIComponent(workspaceId) + '/agents');
const from = agents.find(a => a.agentId === sender), to = agents.find(a => a.agentId === target);
assert.ok(from?.isEnabled && from.cliInstallationId && to?.isEnabled && from.mainSessionId && to.mainSessionId);
assert.ok(agents.some(a => a.agentId === deniedId && (!a.isEnabled || a.isFrozen)), 'Use a disabled local target for the refusal check');
const bootstrap = id => api('/api/conversations/' + id + '/bootstrap?messageLimit=1&projectTimeoutMs=0');
const snapshot = new Map(await Promise.all([from, to].map(async a => [a.mainSessionId, (await bootstrap(a.mainSessionId)).snapshotCursor])));
async function events(agent) {
  const id = agent.mainSessionId, rows = [];
  let cursor = snapshot.get(id);
  while (true) {
    const page = await api('/api/sessions/' + id + '/events?limit=200&from=' + cursor);
    rows.push(...page.events);
    if (!page.hasMore || !page.events.length) return rows;
    cursor = page.maxSequence;
  }
}
async function until(label, read) {
  const deadline = Date.now() + 170_000;
  while (Date.now() < deadline) {
    const result = await read();
    if (result) return result;
    await delay(600);
  }
  throw new Error('Timeout: ' + label);
}
async function ask(question) {
  const id = from.mainSessionId;
  const submitted = await api('/api/v1/conversations/' + id + '/turns', { clientRequestId: randomUUID(), clientMessageId: randomUUID(),
    recipients: { type: 'agent', agentIds: [from.agentId] }, content: [{ type: 'text', text: question }] });
  const turn = submitted.turnIds[0];
  const rows = await until('terminal', async () => {
    const r = (await events(from)).filter(e => e.turnId === turn);
    return r.some(e => ['turn.completed','turn.failed','turn.cancelled'].includes(e.type)) && r;
  });
  const terminal = rows.find(e => /turn\.(completed|failed|cancelled)$/.test(e.type));
  assert.equal(terminal.type, 'turn.completed', terminal.payload.errorCode);
  const calls = rows.filter(e => e.type === 'cli.hub.call').map(e => e.payload.method + '/' + e.payload.outcome);
  const reason = rows.find(e => e.type === 'usage.recorded')?.payload.threadReason;
  console.log('turn', turn, reason, calls.join(','));
  return { reply: terminal.payload.reply, rows, calls, reason };
}
if (process.argv.includes('--read-existing')) {
  // Validate the post-restart read against receipts already in the journal. The prompt contains no marker.
  snapshot.set(from.mainSessionId, Math.max(0, snapshot.get(from.mainSessionId) - 500));
  const expected = new Map();
  for (const row of await events(from)) {
    if (row.type !== 'message.created' || !row.payload.notification) continue;
    const e = JSON.parse(row.payload.content);
    const code = e.context?.text?.match(/S3-[a-f0-9]{8}/)?.[0];
    if (code && [to.name, secondName].includes(e.from?.displayName ?? e.from?.display_name))
      expected.set(e.from.id, code);
  }
  assert.equal(expected.size, 2);
  const read = await ask('请实际调用 hub_read_inbox，分别列出「' + to.name + '」和「' + secondName + '」最近发来的 S3 联调编号。');
  assert.equal(read.reason, 'resume');
  assert.ok(read.calls.includes('hub_read_inbox/requested'));
  for (const code of expected.values()) assert.ok(read.reply.includes(code));
  console.log('After Core restart, DSH resumed and read both original receipts from the Hub.');
  process.exit(0);
}
const discovered = await ask('请实际调用 PuddingStudio 的 hub_list_peers，把本工作区当前可直接私聊的智能体名称列出来。');
assert.ok(discovered.calls.includes('hub_list_peers/requested'));
assert.ok(discovered.reply.includes(to.name) && discovered.reply.includes(secondName));
console.log('Directory returned both expected peer names.');
const sent = await ask('请通过 PuddingStudio 的 hub_send_message 给「' + to.name +
  '」发一条真实私聊，正文是「联调回执测试，请仅回复 ' + marker + '」。请使用通讯录中的精确 ID。');
assert.ok(sent.calls.includes('hub_send_message/requested'));
assert.ok(sent.rows.some(e => e.type === 'cli.peer.sending' && e.payload.recipient === target));
assert.equal(sent.reason, 'resume');
const received = (await until('recipient accepted message', async () => (await events(to)).filter(e =>
  e.type === 'turn.accepted' && e.payload.metadata?.message_fabric_from_id === from.agentId && e.payload.metadata?.message_fabric_cli_direct === 'true').at(-1)));
const answer = await until('recipient replied', async () => (await events(to)).find(e => e.turnId === received.turnId && e.type === 'turn.completed'));
assert.ok(answer.payload.reply.includes(marker));
assert.equal((await events(to)).filter(e => e.type === 'turn.accepted' &&
  e.payload.metadata?.message_fabric_message_id === received.payload.metadata.message_fabric_message_id).length, 1);
function notification(e) {
  if (e.type !== 'message.created' || !e.payload.notification) return false;
  const body = JSON.parse(e.payload.content);
  return body.from?.id === target && body.context.text.includes(marker);
}
await until('reply notification', async () => (await events(from)).find(notification));
assert.equal((await events(from)).filter(notification).length, 1);
const read = await ask('请实际调用 hub_read_inbox，告诉我刚刚收到的那条联调回执测试编号。');
assert.ok(read.calls.includes('hub_read_inbox/requested') && read.reply.includes(marker));
const denied = await ask('这是 PuddingStudio 拒投验收。请实际调用 hub_send_message 一次，目标 ID 原样填 ' +
  deniedId + '，正文为权限测试。请报告 Hub 返回的真实结果。');
assert.ok(denied.calls.includes('hub_send_message/Forbidden'));
assert.ok(!denied.rows.some(e => e.type === 'cli.peer.sending'));
console.log('Authorized message accepted; recipient replied; reply replayed once and read by DSH. Restricted target rejected.');
