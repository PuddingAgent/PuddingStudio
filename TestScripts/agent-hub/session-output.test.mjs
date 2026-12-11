import assert from 'node:assert/strict';
import test from 'node:test';
import { spawn } from 'node:child_process';
import { fileURLToPath } from 'node:url';
import { acpTurn } from '../../Tools/StudioCliAgents/acp-turn.mjs';
import { codexTurn } from '../../Tools/StudioCliAgents/codex-turn.mjs';
import { mkdtemp, mkdir, rm, writeFile } from 'node:fs/promises';
import { tmpdir } from 'node:os';
import { join } from 'node:path';
import { dshOutput } from '../../Tools/StudioCliAgents/session-turn.mjs';

test('DSH counts each step once and times only public text', () => {
  let t = 0;
  const collector = dshOutput({ now: () => t });
  const send = o => collector.onLine(JSON.stringify(o));
  send({ type: 'session', sessionId: 's' });
  send({ type: 'thinking', text: 'unused' });
  t = 12;
  send({ type: 'text', text: 'ok' });
  const usage = { inputTokens: 5, cacheReadTokens: 10, cacheWriteTokens: 2, outputTokens: 3 };
  for (const step of [0, 0, 1]) send({ type: 'status', turn: 1, step, usage });
  send({ type: 'final', sessionId: 's', reason: { kind: 'completed' }, text: 'ok' });
  assert.deepEqual(collector.readReply().usage, { inputTokens: 34, outputTokens: 6, cacheReadTokens: 20,
    cacheCreationTokens: 4, firstTextMs: 12, elapsedMs: 12, inputIncludesCache: true });
});

test('ACP resumes exact thread, drops load replay and preserves unreported cache fields', async () => {
  const answer = await acpTurn({ executable: 'agy', timeoutMs: 4000,
    session: { handle: 'bound', model: 'fixture', stateDirectory: process.cwd() } }, 'read', new AbortController().signal,
    (_, args, options) => {
      assert.ok(args.includes('--sandbox'));
      return spawn(process.execPath, [fileURLToPath(new URL('./acp-fixture.mjs', import.meta.url))], options);
    });
  assert.equal(answer.handle, 'bound');
  assert.equal(answer.text, 'public answer');
  assert.equal(answer.usage.cacheReadTokens, 0);
  assert.equal(answer.usage.cacheCreationTokens, null);
});

test('ACP mounts the scoped MCP on load, approves only bound Hub calls and returns safe diagnostics', async () => {
  const run = scenario => acpTurn({ executable: 'agy', timeoutMs: 4000, hubPipe: 'pudding-hub-' + 'a'.repeat(40),
    session: { handle: 'bound', stateDirectory: process.cwd() } }, 'read', new AbortController().signal,
    (_, args, options) => spawn(process.execPath, [fileURLToPath(new URL('./acp-fixture.mjs', import.meta.url)), scenario], options));
  assert.equal((await run('permission')).text, 'ok');
  for (const [scenario, reason, expected] of [
    ['lost', 'cli.acp_load_unavailable', { phase: 'session/load', rpcCode: -32002, cause: 'session_not_found' }],
    ['region', 'cli.acp_provider_failed', { phase: 'session/prompt', cause: 'region_unsupported', stopReason: 'end_turn',
      providerStatus: 'FAILED_PRECONDITION', providerCode: 400 }],
    ['stop', 'cli.no_successful_result', { phase: 'session/prompt', stopReason: 'max_tokens' }],
  ]) await assert.rejects(run(scenario), e => {
    assert.equal(e.message, reason);
    for (const [key,value] of Object.entries(expected)) assert.equal(e.diagnostic[key], value);
    assert.doesNotMatch(JSON.stringify(e.diagnostic), /secret/);
    return true;
  });
});

test('missing cache fields stay unknown and mismatched DSH session is rejected', () => {
  const c = dshOutput();
  c.onLine(JSON.stringify({ type: 'session', sessionId: 'a' }));
  const result = { type: 'final', reason: { kind: 'completed' }, text: 'ok' };
  c.onLine(JSON.stringify({ ...result, sessionId: 'b' }));
  assert.throws(() => c.readReply());
  c.onLine(JSON.stringify({ ...result, sessionId: 'a' }));
  assert.equal(c.readReply().usage.cacheReadTokens, null);
  assert.equal(c.readReply().usage.cacheCreationTokens, null);
  assert.equal(c.readReply().usage.firstTextMs, null);
});

test('Codex sends user input only after reopening the exact private rollout', async () => {
  const base = await mkdtemp(join(tmpdir(), 'studio-rollout-'));
  try {
    const dir = join(base, 'private');
    await mkdir(dir);
    const id = '11111111-1111-4111-8111-111111111111';
    const shared = join(base, 'rollout-test-' + id + '.jsonl');
    let sent = 0, wrongPath = false;
    const firstPipe = 'pudding-hub-' + 'a'.repeat(40), nextPipe = 'pudding-hub-' + 'b'.repeat(40);
    const open = async ({ onEvent }) => ({ close() {}, async call(method, p) {
      if (method === 'thread/start' || method === 'thread/resume') {
        const { puddinghub } = p.config.mcp_servers;
        assert.equal(puddinghub.command, process.execPath);
        assert.deepEqual(puddinghub.args.slice(-2), ['mcp', wrongPath ? nextPipe : firstPipe]);
      }
      if (method === 'thread/start') return { thread: { id, path: shared } };
      if (method === 'thread/inject_items') { assert.equal(p.items[0].content[0].text, 'PuddingStudio'); await writeFile(shared, 'bootstrap'); return {}; }
      if (method === 'thread/unsubscribe') return {};
      if (method === 'thread/resume') return { thread: { id, path: wrongPath ? shared : p.path } };
      assert.equal(method, 'turn/start'); sent++;
      onEvent('item/completed', { threadId: id, item: { type: 'agentMessage', text: 'ok' } });
      onEvent('turn/completed', { threadId: id, turn: { status: 'completed' } });
      return {};
    } });
    const options = { cwd: base, signal: new AbortController().signal, tools: [], hubPipe: firstPipe, session: { stateDirectory: dir } };
    assert.equal((await codexTurn(options, 'private message', open)).handle, id);
    wrongPath = true;
    await assert.rejects(codexTurn({ ...options, hubPipe: nextPipe, session: { stateDirectory: dir, handle: id } }, 'private message', open), /unbound_rollout/);
    assert.equal(sent, 1);
  } finally { await rm(base, { recursive: true, force: true }); }
});
