import assert from 'node:assert/strict';
import { mkdtempSync, rmSync } from 'node:fs';
import { tmpdir } from 'node:os';
import { join } from 'node:path';
import test from 'node:test';
import { setTimeout as delay } from 'node:timers/promises';
import { providers } from '../Tools/StudioCliAgents/providers.mjs';
import { runTurn } from '../Tools/StudioCliAgents/process-turn.mjs';
import { deliver, openJournal, serveLease } from '../Tools/StudioCliAgents/worker.mjs';

const signal = new AbortController().signal;
const item = { sequence: 3, messageId: 'm3', kind: 'delegation', fromKind: 'user', conversationId: 'c', text: '你好\n$(& " | %)' };
function database(t) {
  const dir = mkdtempSync(join(tmpdir(), 'studio-cli-test-'));
  const file = join(dir, 'state.sqlite');
  t.after(() => rmSync(dir, { recursive: true, force: true }));
  return file;
}

test('CLI text crosses stdin intact, independently of shell metacharacters', async () => {
  const driver = { file: process.execPath, args: ['-e', 'process.stdin.pipe(process.stdout)'], readReply: s => s };
  assert.equal(await runTurn(driver, item.text, signal), item.text);
  assert.throws(() => providers.dsh().readReply('   '), /empty_reply/);
  assert.throws(() => providers.dsh().readReply('a'.repeat(16001)), /reply_too_long/);
});

test('Antigravity sends exactly one user frame and publishes only a successful terminal response', () => {
  const driver = providers.antigravity();
  assert.deepEqual(JSON.parse(driver.encode(item.text)), { event: 'user', message: { content: item.text } });
  const update = JSON.stringify({ event: 'step_update', step_update: { text_delta: 'intermediate' } });
  const terminal = status => JSON.stringify({ event: 'result', result: { status, response: 'reply\n' } });
  assert.equal(driver.readReply(update + '\n' + terminal('SUCCESS')), 'reply');
  assert.throws(() => driver.readReply(update), /no_successful_result/);
  assert.throws(() => driver.readReply(terminal('ERROR')), /no_successful_result/);
});

test('a provider login failure yields a stable receipt reason and keeps its diagnostic private', async () => {
  const driver = { file: process.execPath, args: ['-e', 'console.error("ACCOUNT_SIGN_IN_REQUIRED: diagnostic");process.exit(1)'] };
  await assert.rejects(runTurn(driver, item.text, signal), { message: 'cli.auth_required' });
});

test('a CLI that hangs is stopped at the configured deadline', async () => {
  const driver = { file: process.execPath, args: ['-e', 'setInterval(() => {}, 1000)'] };
  await assert.rejects(runTurn(driver, item.text, signal, 250), { message: 'cli.timeout' });
});

test('a lost acknowledgement retries the saved result without a second CLI turn', async t => {
  const file = database(t);
  let journal = openJournal(file);
  const result = { state: 'completed', text: 'reply', turnId: item.messageId };
  try {
    await assert.rejects(deliver(item, journal, async () => 'reply', async () => { throw Error('offline'); }, signal));
    assert.throws(() => openJournal(file), /locked/);
  } finally { journal.close(); }
  journal = openJournal(file);
  try {
    await deliver(item, journal, assert.fail, async (id, saved) => { assert.deepEqual(saved, result); }, signal);
    await deliver(item, journal, assert.fail, assert.fail, signal);
    assert.equal(journal.read().cursor, item.sequence);
  } finally { journal.close(); }
});

test('a crash during a turn records interruption, and other senders cannot invoke the native CLI', async t => {
  const journal = openJournal(database(t));
  try {
    journal.start(item.messageId);
    const reasons = [];
    const settle = async (_, result) => reasons.push(result.reason);
    await deliver(item, journal, assert.fail, settle, signal);
    await deliver({ ...item, messageId: 'm4', sequence: 4, fromKind: 'agent' }, journal, assert.fail, settle, signal);
    await deliver({ ...item, messageId: 'm5', sequence: 5, kind: 'message' }, journal, assert.fail, assert.fail, signal);
    assert.deepEqual(reasons, ['cli.interrupted', 'cli.unsupported_sender']);
    assert.equal(journal.read().cursor, 5);
  } finally { journal.close(); }
});

test('a long turn renews its lease before publishing the reply', async t => {
  const journal = openJournal(database(t));
  const stop = new AbortController();
  let renewals = 0;
  const lease = () => ({ leaseId: 'lease', expiresAtUtc: new Date(Date.now() + 400).toISOString() });
  const bus = { renew: async () => { if (++renewals === 1) throw new Error('transient'); return lease(); }, inbox: async () => ({ items: [item] }),
    settle: async () => stop.abort() };
  try {
    await serveLease(bus, lease(), journal, async () => { await delay(450); return 'reply'; }, stop.signal);
    assert.ok(renewals >= 2);
    assert.equal(journal.read().cursor, 3);
  } finally { journal.close(); }
});
