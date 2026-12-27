import assert from 'node:assert/strict';
import test from 'node:test';
import { spawn } from 'node:child_process';
import { fileURLToPath } from 'node:url';
import { acpTurn } from '../../Tools/StudioCliAgents/acp-turn.mjs';
import { assignmentCommand, codexPolicy, codexTurn, extractFileApprovalPaths, extractPatchPaths } from '../../Tools/StudioCliAgents/codex-turn.mjs';
import { mkdtemp, mkdir, readFile, rm, writeFile } from 'node:fs/promises';
import { tmpdir } from 'node:os';
import { join } from 'node:path';
import { dshOutput, dshModelPatch, streamSessionTurn } from '../../Tools/StudioCliAgents/session-turn.mjs';
import { dshPermissionArgs, providers } from '../../Tools/StudioCliAgents/providers.mjs';
import { listModels } from '../../Tools/StudioCliAgents/model-catalog.mjs';

test('assignment approval unwraps exactly one Codex command, preserving the entire script', () => {
  const ps = String.raw`"C:\\Users\\test\\AppData\\Local\\Microsoft\\WindowsApps\\pwsh.exe"`;
  assert.equal(assignmentCommand(ps + " -Command 'git status'"), 'git status');
  assert.equal(assignmentCommand(ps + ' -NoProfile -Command Get-Location'), 'Get-Location');
  assert.equal(assignmentCommand(ps + String.raw` -Command "Get-Content .\\code_map.md"`), String.raw`Get-Content .\code_map.md`);
  assert.equal(assignmentCommand(ps + ' -Command "rg -n \'CLI|Hub\' code_map.md"'), "rg -n 'CLI|Hub' code_map.md");
  assert.equal(assignmentCommand(['pwsh', '-Command', 'git status; git push']), 'git status; git push');
  assert.equal(assignmentCommand('git status'), 'git status');
  for (const bad of [ps + " -Command 'git status' && git push", ps + " -Command 'git status' extra",
    ps + " -Command 'git status", ['pwsh', '-File', 'x', '-Command', 'git status']])
    assert.equal(assignmentCommand(bad), undefined);
});

test('model discovery uses fixed vendor commands and returns only public choices', async () => {
  assert.deepEqual(await listModels({ driver: 'antigravity', executable: process.execPath }, null, async (_, args) => {
    assert.deepEqual(args, ['models']);
    return { stdout: 'gemini-4\tGemini 4\r\nwarning\r\nbad id\tIgnore' };
  }), { 'gemini-4': 'Gemini 4' });
  let closed = false;
  const models = await listModels({ driver: 'codex', executable: process.execPath }, async () => ({
    async call(method) {
      assert.equal(method, 'model/list');
      return { data: [{ model: 'gpt-6', displayName: 'GPT 6' }, { id: 'hidden', hidden: true }] };
    },
    close() { closed = true; },
  }));
  assert.deepEqual(models, { 'gpt-6': 'GPT 6' });
  assert.equal(closed, true);
});

test('DSH override retains desktop account and never duplicates the default-model patch', () => {
  const account = '- id: agent-default-model\r\n  config:\r\n    provider: deepseek-account\r\n    model: deepseek-flash\r\n';
  assert.equal(dshModelPatch(account).modelId, 'deepseek-flash');
  const selected = dshModelPatch(account, 'deepseek-v4-pro');
  assert.equal(selected.patch, account.replace('deepseek-flash', '"deepseek-v4-pro"'));
  assert.equal(selected.modelId, 'deepseek-v4-pro');
  assert.match(dshModelPatch('', 'custom').patch, /model: "custom"/);
});

test('DSH counts each step once and times only public text', () => {
  let t = 0;
  const deltas = [];
  const collector = dshOutput({ now: () => t }, undefined, delta => deltas.push(delta));
  const send = o => collector.onLine(JSON.stringify(o));
  send({ type: 'session', sessionId: 's', modelId: 'deepseek-v4.1-flash' });
  send({ type: 'thinking', text: 'unused' });
  send({ type: 'text', sessionId: 'wrong', text: 'wrong conversation' });
  t = 12;
  send({ type: 'text', text: 'o' });
  send({ type: 'text', text: 'k' });
  assert.deepEqual(deltas, ['o', 'k']);
  const usage = { inputTokens: 5, cacheReadTokens: 10, cacheWriteTokens: 2, outputTokens: 3 };
  for (const step of [0, 0, 1]) send({ type: 'status', turn: 1, step, usage });
  send({ type: 'status', sessionId: 'other', turn: 1, step: 2, usage });
  send({ type: 'final', sessionId: 's', reason: { kind: 'completed' }, text: 'ok' });
  assert.equal(collector.readReply().modelId, 'deepseek-v4.1-flash');
  assert.deepEqual(collector.readReply().usage, { inputTokens: 34, outputTokens: 6, cacheReadTokens: 20,
    contextSource: 'request', contextUsedTokens: 20, cacheCreationTokens: 4, firstTextMs: 12, elapsedMs: 12, inputIncludesCache: true });
});

test('ACP resumes exact thread, drops load replay and preserves unreported cache fields', async () => {
  const deltas = [];
  const answer = await acpTurn({ executable: 'agy', timeoutMs: 4000, onText: delta => deltas.push(delta),
    session: { handle: 'bound', model: 'fixture', stateDirectory: process.cwd() } }, 'read', new AbortController().signal,
    (_, args, options) => {
      assert.ok(args.includes('--sandbox'));
      return spawn(process.execPath, [fileURLToPath(new URL('./acp-fixture.mjs', import.meta.url))], options);
    });
  assert.equal(answer.handle, 'bound');
  assert.equal(answer.modelId, 'fixture');
  assert.equal(answer.text, 'public answer');
  assert.deepEqual(deltas, ['public', ' answer']);
  assert.equal(answer.usage.contextUsedTokens, 42);
  assert.equal(answer.usage.contextWindowTokens, 8000);
  assert.equal(answer.usage.contextSource, 'cli');
  assert.equal(answer.usage.cacheReadTokens, 0);
  assert.equal(answer.usage.cacheCreationTokens, null);
});

function modelTurn(scenario, waits, { handle, timeoutMs = 60000 } = {}) {
  return acpTurn({ executable: 'agy', timeoutMs, session: { handle, model: 'chosen', stateDirectory: process.cwd() } },
    'question', new AbortController().signal,
    (_, args, options) => spawn(process.execPath, [fileURLToPath(new URL('./acp-fixture.mjs', import.meta.url)), scenario], options),
    async ms => { waits.push(ms); });
}

test('ACP waits past a failed catalog refresh and selects the requested model before prompting', async () => {
  for (const handle of [undefined, 'bound']) {
    const waits = [];
    const answer = await modelTurn('model-recover', waits, { handle });
    assert.equal(waits.length, 1);
    assert.ok(waits[0] > 10000);
    assert.equal(answer.handle, 'bound');
    assert.equal(answer.modelId, 'chosen');
    assert.equal(answer.text, 'ok');
  }
});

test('ACP keeps the current model and distinguishes unavailable choices from missing catalogs and invalid params', async () => {
  const waits = [];
  const current = await modelTurn('model-current', waits, { handle: 'bound' });
  assert.equal(current.modelName, 'Current');
  assert.deepEqual(waits, []);
  for (const [scenario, reason, timeoutMs, retries] of [
    ['model-removed', 'cli.model_unavailable', 60000, 0],
    ['model-invalid', 'cli.acp_request_failed', 60000, 0],
    ['model-offline', 'cli.model_catalog_unavailable', 60000, 2],
    ['model-offline', 'cli.model_catalog_unavailable', 4000, 0],
  ]) {
    const delays = [];
    await assert.rejects(modelTurn(scenario, delays, { handle: 'bound', timeoutMs }), error => {
      assert.equal(error.message, reason);
      assert.equal(error.diagnostic.phase, 'session/set_model');
      assert.equal(error.diagnostic.rpcCode, -32602);
      assert.doesNotMatch(JSON.stringify(error.diagnostic), /secret/);
      return true;
    });
    assert.equal(delays.length, retries);
  }
});

test('ACP mounts the scoped MCP on load, approves only bound Hub calls and returns safe diagnostics', async () => {
  const deltas = [];
  const run = scenario => acpTurn({ executable: 'agy', timeoutMs: 4000, onText: delta => deltas.push(delta), hubPipe: 'pudding-hub-' + 'a'.repeat(40),
    session: { handle: 'bound', stateDirectory: process.cwd() } }, 'read', new AbortController().signal,
    (_, args, options) => spawn(process.execPath, [fileURLToPath(new URL('./acp-fixture.mjs', import.meta.url)), scenario], options));
  assert.equal((await run('permission')).text, 'ok');
  for (const [scenario, reason, expected] of [
    ['lost', 'cli.acp_load_unavailable', { phase: 'session/load', rpcCode: -32002, cause: 'session_not_found' }],
    ['region', 'cli.acp_provider_failed', { phase: 'session/prompt', cause: 'region_unsupported', stopReason: 'end_turn',
      providerStatus: 'FAILED_PRECONDITION', providerCode: 400 }],
    ['stop', 'cli.no_successful_result', { phase: 'session/prompt', stopReason: 'max_tokens' }],
    ['empty', 'cli.empty_reply', { phase: 'session/prompt', stopReason: 'end_turn' }],
  ]) await assert.rejects(run(scenario), e => {
    assert.equal(e.message, reason);
    for (const [key,value] of Object.entries(expected)) assert.equal(e.diagnostic[key], value);
    assert.doesNotMatch(JSON.stringify(e.diagnostic), /secret/);
    return true;
  });
  assert.deepEqual(deltas, ['ok']);
});

test('ACP requests a single directory decision, rejects compound commands and explains empty stops', async () => {
  const calls = [];
  const run = (scenario, message) => acpTurn({ executable: 'agy', timeoutMs: 4000, hubPipe: 'pudding-hub-' + 'a'.repeat(40),
    session: { handle: 'bound', stateDirectory: process.cwd() },
    async requestTool(...args) { calls.push(args); return { allowed: message === 'allow_once', message }; }
  }, '看一下，D:\\Project folder', new AbortController().signal,
  (_, args, options) => spawn(process.execPath, [fileURLToPath(new URL('./acp-fixture.mjs', import.meta.url)), scenario], options));
  assert.equal((await run('directory', 'allow_once')).text, 'example.txt');
  assert.deepEqual(calls, [['dir', 'studio_list_directory', { path: 'D:\\Project folder' }]]);
  for (const reason of ['cli.approval_denied', 'cli.approval_timeout'])
    await assert.rejects(run('directory', reason), e => e.message === reason && e.diagnostic.stopReason === 'end_turn');
  await assert.rejects(run('compound', 'allow_once'), /cli.tool_denied/);
  assert.equal((await run('listing', 'allow_once')).text, 'example.txt');
  await assert.rejects(run('recursive', 'allow_once'), /cli.tool_denied/);
  assert.equal(calls.length, 4);
});

test('a continued project request uses scoped native file reads and distinguishes a denied read', async () => {
  const calls = [];
  const run = (scenario, message) => acpTurn({ executable: 'agy', timeoutMs: 4000, hubPipe: 'pudding-hub-' + 'a'.repeat(40),
    session: { handle:'bound', stateDirectory:process.cwd() },
    async requestTool(...args) { calls.push(args); return { allowed: message === 'allow_once', message }; }
  }, '我们开始', new AbortController().signal,
  (_, args, options) => spawn(process.execPath, [fileURLToPath(new URL('./acp-fixture.mjs', import.meta.url)), scenario], options));
  assert.equal((await run('read-doc', 'allow_once')).text, '项目概览');
  assert.deepEqual(calls, [['doc', 'studio_read_file', {path:'D:\\Project\\code_map.md'}]]);
  for (const reason of ['cli.read_scope', 'cli.read_timeout', 'cli.read_denied'])
    await assert.rejects(run('read-doc', reason), e => e.message === reason && e.diagnostic.stopReason === 'end_turn');
  for (const scenario of ['read-extra', 'read-escape', 'read-shell', 'read-zero', 'read-negative',
    'read-null', 'read-large', 'read-order', 'read-decimal', 'read-malformed'])
    await assert.rejects(run(scenario, 'allow_once'), /cli.read_denied/);
  assert.equal(calls.length, 4);
  for (const scenario of ['read-range', 'read-strings', 'read-start', 'read-end']) {
    assert.equal((await run(scenario, 'allow_once')).text, '项目概览');
    assert.deepEqual(calls.at(-1), calls[0]);
  }
  assert.equal(calls.length, 8);
});

test('peer reply recovers once as text without host tools and never synthesizes a successful reply', async () => {
  const calls = [], deltas = [];
  const run = scenario => acpTurn({
    executable:'agy', timeoutMs:4000, peerReply:true,
    session:{handle:'bound',stateDirectory:process.cwd()}, onText:t => deltas.push(t),
    async requestTool(...args) { calls.push(args); return {allowed:true}; }
  }, '我们开始 secret', new AbortController().signal,
  (_, args, options) => spawn(process.execPath, [fileURLToPath(new URL('./acp-fixture.mjs', import.meta.url)), scenario], options));
  const reply = await run('peer-recover');
  assert.equal(reply.text, '未读取源码，请提供相关函数片段。');
  await assert.rejects(run('peer-silent'), /cli.tool_denied/);
  assert.deepEqual(calls, []);
  assert.deepEqual(deltas, [reply.text]);
});

test('direct chat continues once without tool access after a silent rejection, never replays the task', async () => {
  const calls = [], deltas = [];
  const run = (scenario, message = 'cli.read_denied') => acpTurn({
    executable:'agy', timeoutMs:4000, userChat:true, hubPipe:'pudding-hub-' + 'a'.repeat(40),
    session:{handle:'bound',stateDirectory:process.cwd()}, onText: t => deltas.push(t),
    async requestTool(...args) { calls.push(args); return { allowed:false, message }; }
  }, '我们开始', new AbortController().signal,
  (_, args, options) => spawn(process.execPath, [fileURLToPath(new URL('./acp-fixture.mjs', import.meta.url)), scenario], options));
  const reply = await run('read-recover');
  assert.equal(reply.text, '已读到项目说明，后续文件暂不可读。');
  assert.deepEqual(deltas, [reply.text]);
  assert.equal(reply.usage.inputTokens, 17);
  assert.equal(reply.usage.outputTokens, 9);
  assert.equal((await run('read-answered')).text, '已有答复');
  await assert.rejects(run('read-cancel'), /cli.no_successful_result/);
  assert.match((await run('read-retry', 'cli.read_scope')).text, /项目的可读范围/);
  assert.match((await run('read-doc', 'cli.read_timeout')).text, /审批暂时没有结果/);
  assert.match((await run('read-malformed')).text, /行号不受支持/);
  assert.equal(calls.length, 5);
  assert.deepEqual(deltas.slice(1,2), ['已有答复']);
  assert.equal(deltas.length, 5);
});

test('missing cache fields stay unknown and mismatched DSH session is rejected', () => {
  const resumed = dshOutput(performance, 'deepseek-flash', () => assert.fail(), 'bound');
  assert.throws(() => resumed.onLine(JSON.stringify({ type: 'session', sessionId: 'other' })), /invalid_session/);
  const c = dshOutput(performance, 'deepseek-flash');
  c.onLine(JSON.stringify({ type: 'session', sessionId: 'a' }));
  const result = { type: 'final', reason: { kind: 'completed' }, text: 'ok' };
  c.onLine(JSON.stringify({ ...result, sessionId: 'b' }));
  assert.throws(() => c.readReply());
  c.onLine(JSON.stringify({ ...result, sessionId: 'a' }));
  assert.equal(c.readReply().modelName, 'DeepSeek V4.1 Flash');
  assert.equal(c.readReply().usage.cacheReadTokens, null);
  assert.equal(c.readReply().usage.cacheCreationTokens, null);
  assert.equal(c.readReply().usage.firstTextMs, null);
});

for (const [grant, flag] of [['taskDiscussion', '--task-discussion'], ['manageTasks', '--manage-tasks']]) {
  test(`Codex and DSH mount the ${grant} Hub for the corresponding session`, async () => {
    const base = await mkdtemp(join(tmpdir(), 'studio-hub-'));
    const req = { cwd: base, peerReply: grant === 'taskDiscussion', tools: [], hubPipe: 'pudding-hub-' + 'a'.repeat(40),
      session: { stateDirectory: base, [grant]: true }, signal: new AbortController().signal };
    try {
      await assert.rejects(codexTurn(req, 'invite', async () => ({ close() {}, async call(method, params) {
        assert.equal(method, 'thread/start');
        if (req.peerReply) assert.equal(params.config['features.shell_tool'], false);
        assert.deepEqual(params.config.mcp_servers.puddinghub.args.slice(-2), [req.hubPipe, flag]);
        throw new Error('fixture-end');
      } })), /fixture-end/);
      await streamSessionTurn({ ...req, driver: 'dsh', executable: join(base, 'dsh.exe'), desktopAccount: true },
        'invite', req.signal, async () => ({ handle: 'isolated', text: 'ok', usage: {} }));
      const patch = await readFile(join(base, 'session.yml'), 'utf8');
      assert.ok(patch.includes(flag));
      assert.ok(!patch.includes('--assigned-tasks'));
    } finally { await rm(base, { recursive: true, force: true }); }
  });
}

test('Codex sends user input only after reopening the exact private rollout', async () => {
  const base = await mkdtemp(join(tmpdir(), 'studio-rollout-'));
  try {
    const dir = join(base, 'private');
    await mkdir(dir);
    const id = '11111111-1111-4111-8111-111111111111';
    const shared = join(base, 'rollout-test-' + id + '.jsonl');
    let sent = 0, wrongPath = false;
    const deltas = [];
    const firstPipe = 'pudding-hub-' + 'a'.repeat(40), nextPipe = 'pudding-hub-' + 'b'.repeat(40);
    const open = async ({ onEvent }) => ({ close() {}, async call(method, p) {
      if (method === 'thread/start' || method === 'thread/resume') {
        const { puddinghub } = p.config.mcp_servers;
        assert.equal(puddinghub.command, process.execPath);
        assert.deepEqual(puddinghub.args.slice(-2), wrongPath ? [nextPipe, '--assigned-tasks'] : ['mcp', firstPipe]);
      }
      if (method === 'thread/start') return { thread: { id, path: shared } };
      if (method === 'thread/inject_items') { assert.equal(p.items[0].content[0].text, 'PuddingStudio'); await writeFile(shared, 'bootstrap'); return {}; }
      if (method === 'thread/unsubscribe') return {};
      if (method === 'thread/resume') {
        assert.equal(p.threadId, id);
        assert.equal(p.model, sent ? 'second-model' : undefined);
        return { thread: { id, path: wrongPath ? shared : p.path }, model: p.model ?? 'resolved-model' };
      }
      assert.equal(method, 'turn/start');
      assert.equal(p.effort, sent ? 'high' : undefined);
      sent++;
      onEvent('turn/started', { threadId: id, turn: { id: 'turn' } });
      const start = (itemId, phase) => onEvent('item/started', { threadId: id, item: { id: itemId, type: 'agentMessage', phase } });
      const send = (itemId, delta, turnId = 'turn') => onEvent('item/agentMessage/delta', { threadId: id, turnId, itemId, delta });
      start('comment', 'commentary');
      send('comment', 'not an answer');
      start('final', 'final_answer');
      send('final', 'old', 'previous');
      send('comment', 'late');
      send('final', 'o');
      send('final', 'k');
      assert.deepEqual(deltas, ['o', 'k']);
      onEvent('thread/tokenUsage/updated', { threadId: id, turnId: 'turn', tokenUsage: {
        modelContextWindow: 9000, total: { totalTokens: 25000 },
        last: { inputTokens: 100, cachedInputTokens: 8, outputTokens: 5, totalTokens: 105 } } });
      onEvent('item/completed', { threadId: id, item: { type: 'agentMessage', text: 'ok' } });
      onEvent('turn/completed', { threadId: id, turn: { id: 'turn', status: 'completed' } });
      return {};
    } });
    const options = { cwd: base, signal: new AbortController().signal, tools: [], hubPipe: firstPipe,
      session: { stateDirectory: dir }, onText: delta => deltas.push(delta) };
    const result = await codexTurn(options, 'private message', open);
    assert.equal(result.handle, id);
    assert.equal(result.modelId, 'resolved-model');
    assert.equal(result.usage.contextUsedTokens, 105);
    assert.equal(result.usage.contextWindowTokens, 9000);
    assert.equal(result.usage.cacheReadTokens, 8);
    deltas.length = 0;
    const session = { stateDirectory: dir, handle: id, model: 'second-model', parameters: { reasoningEffort: 'high' } };
    const next = await codexTurn({ ...options, session }, 'continue', open);
    assert.equal(next.handle, id);
    assert.equal(next.modelId, 'second-model');
    wrongPath = true;
    await assert.rejects(codexTurn({ ...options, hubPipe: nextPipe, session: { ...session, assignedTasks: true } }, 'private message', open), /unbound_rollout/);
    assert.equal(sent, 2);
  } finally { await rm(base, { recursive: true, force: true }); }
});

test('DSH maps full/fullTemporary to danger-full-access + never and explicitly resets auto/peer modes', async () => {

  for (const mode of ['full', 'fullTemporary']) {

    assert.deepEqual(dshPermissionArgs({ permissionMode: mode }), [

      '--permission-mode', 'danger-full-access', '--approval-policy', 'never',

    ]);

    const driver = providers.dsh({ executable: 'dsh.exe', permissionMode: mode });

    assert.deepEqual(driver.args, [

      '--profile', 'headless', '--permission-mode', 'danger-full-access', '--approval-policy', 'never', '-',

    ]);

  }

  assert.deepEqual(dshPermissionArgs({ permissionMode: 'auto' }), [

    '--permission-mode', 'workspace-write', '--approval-policy', 'ask',

  ]);

  assert.deepEqual(dshPermissionArgs({}), [

    '--permission-mode', 'workspace-write', '--approval-policy', 'ask',

  ]);

  assert.deepEqual(dshPermissionArgs({ peerReply: true, permissionMode: 'full' }), [

    '--permission-mode', 'read-only', '--approval-policy', 'never',

  ]);

  assert.deepEqual(dshPermissionArgs({ peerReply: true, peerNativeTools: true, permissionMode: 'full' }), [

    '--permission-mode', 'danger-full-access', '--approval-policy', 'never',

  ]);

  assert.deepEqual(dshPermissionArgs({ peerReply: true, peerNativeTools: true, permissionMode: 'auto' }), [

    '--permission-mode', 'workspace-write', '--approval-policy', 'ask',

  ]);



  const base = await mkdtemp(join(tmpdir(), 'studio-dsh-perm-'));

  try {

    const captured = [];

    const runStub = async driver => {

      captured.push([...driver.args]);

      return { handle: 'session-1', text: 'ok', modelId: 'deepseek-flash', usage: {} };

    };

    const fakeExe = join(base, 'dsh.exe');

    for (const [permissionMode, handle, peerReply, peerNativeTools] of [

      ['full', undefined, false, false],

      ['fullTemporary', 'session-1', false, false],

      ['auto', 'session-1', false, false],

      ['full', 'session-1', true, false],

      ['full', 'session-1', true, true],

    ]) {

      await streamSessionTurn({

        driver: 'dsh', executable: fakeExe, desktopAccount: true, permissionMode, peerReply, peerNativeTools,
        hubPipe: 'pudding-hub-' + 'a'.repeat(40),
        session: { stateDirectory: base, handle, model: handle ? 'deepseek-v4-pro' : 'deepseek-flash', assignedTasks: peerReply },
      }, 'probe', new AbortController().signal, runStub);
      const patch = await readFile(join(base, 'session.yml'), 'utf8');
      assert.equal(patch.includes('--assigned-tasks'), peerReply);
      if (handle) {
        assert.ok(patch.includes('model: "deepseek-v4-pro"'));
        assert.equal(captured.at(-1)[captured.at(-1).indexOf('--session-id') + 1], handle);
      }
    }

    const modePair = args => [args[args.indexOf('--permission-mode') + 1], args[args.indexOf('--approval-policy') + 1]];

    assert.deepEqual(modePair(captured[0]), ['danger-full-access', 'never']);

    assert.deepEqual(modePair(captured[1]), ['danger-full-access', 'never']);

    assert.ok(captured[1].includes('--session-id'));

    assert.deepEqual(modePair(captured[2]), ['workspace-write', 'ask']);

    assert.ok(captured[2].includes('--session-id'));

    assert.deepEqual(modePair(captured[3]), ['read-only', 'never']);

    assert.deepEqual(modePair(captured[4]), ['danger-full-access', 'never']);

  } finally {

    await rm(base, { recursive: true, force: true });

  }

});

test('ACP direct chat uses native approvals and keeps invalid reads local', async () => {

  const calls = [];

  const run = (scenario, allowed, userChat = true) => acpTurn({

    executable: 'agy', timeoutMs: 6000, userChat, hubPipe: 'pudding-hub-' + 'a'.repeat(40),

    session: { handle: 'bound', stateDirectory: process.cwd() },

    async requestTool(...args) {

      calls.push(args);

      return { allowed, message: allowed ? 'allow_once' : '安全边界拦截：目标不可访问。' };

    }

  }, '看一下，D:\\Project folder', new AbortController().signal, (_, args, options) => {

    assert.equal(args.includes('--sandbox'), !userChat);

    return spawn(process.execPath, [fileURLToPath(new URL('./acp-fixture.mjs', import.meta.url)), scenario], options);

  });

  assert.equal((await run('directory', true)).text, 'example.txt');

  assert.deepEqual(calls[0], ['dir', 'studio_native_tool',

    { category: 'shell', toolName: 'run_command', command: 'Get-ChildItem "D:\\Project folder"' }]);

  assert.match((await run('read-doc', false)).text, /安全边界拦截/);

  assert.deepEqual(calls[1], ['doc', 'studio_native_tool',

    { category: 'read', toolName: 'read_file', path: 'D:\\Project\\code_map.md' }]);

  assert.match((await run('read-malformed', true)).text, /行号不受支持/);

  assert.equal(calls.length, 2);

  assert.equal((await run('read-doc', true, false)).text, '项目概览');

  assert.equal(calls[2][1], 'studio_read_file');

});



async function acpFullPermission(tool, requestTool, peerReply = true) {
  const result = await acpTurn({
    executable: 'agy', timeoutMs: 6000, permissionMode: 'full',
    peerReply, peerNativeTools: peerReply, userChat: !peerReply, requestTool,
    session: { handle: 'bound', stateDirectory: process.cwd() },
  }, 'probe', new AbortController().signal, (_, args, options) => {
    assert.equal(args.includes('--sandbox'), false);
    return spawn(process.execPath, [fileURLToPath(new URL('./acp-fixture.mjs', import.meta.url)),
      'native', JSON.stringify({ toolCallId: 'native-1', ...tool })], options);
  });
  return result.text;
}

test('ACP full peer sends all three red lines and pathless writes to Core and honors rejection', async () => {
  const system = 'C:\\Windows\\Temp\\probe.txt', secret = 'D:\\repo\\config\\security.json';
  const calls = [];
  const reject = async (...args) => { calls.push(args); return { allowed: false }; };
  for (const tool of [
    { name: 'write_file', kind: 'edit', rawInput: { Path: system } },
    { name: 'edit_file', kind: 'edit', rawInput: { TargetFile: secret, DirectoryPath: 'D:\\repo' } },
    { name: 'run_command', kind: 'execute', rawInput: { CommandLine: 'format c: /q' } },
    { name: 'write_file', title: 'D:\\repo\\safe.txt', rawInput: { Content: 'probe' } },
    { name: 'edit_file', rawInput: { DirectoryPath: 'D:\\repo', CommandLine: 'echo ok' } },
    { name: 'edit_file', rawInput: { Path: 'D:\\repo\\safe.txt', TargetFile: secret } },
  ]) assert.equal(await acpFullPermission(tool, reject), 'no', tool.name);
  assert.deepEqual(calls, [
    { category: 'write', toolName: 'write_file', path: system },
    { category: 'write', toolName: 'edit_file', path: secret },
    { category: 'shell', toolName: 'run_command', command: 'format c: /q' },
    { category: 'write', toolName: 'write_file' },
    { category: 'write', toolName: 'edit_file' },
    { category: 'write', toolName: 'edit_file' },
  ].map(args => ['native-1', 'studio_native_tool', args]));
});

test('ACP full peer forwards native workspace arguments and only selects allow_once', async () => {
  const path = 'D:\\repo\\src\\Program.cs';
  const calls = [];
  const allow = async (...args) => { calls.push(args); return { allowed: true }; };
  for (const tool of [
    { name: 'read_file', kind: 'read', rawInput: { Path: path, StartLine: '2', EndLine: 20, Encoding: 'utf8' } },
    { name: 'read_file', rawInput: { Path: path, StartLine: null, EndLine: 3 } },
    { name: 'edit_file', kind: 'edit', rawInput: { Path: path, ReplacementContent: 'updated' } },
    { name: 'write_file', rawInput: { TargetFile: path, Overwrite: true, CodeContent: 'sample' } },
    { name: 'run_command', rawInput: { CommandLine: 'dotnet test', Cwd: 'D:\\repo' } },
  ]) assert.equal(await acpFullPermission(tool, allow), 'one', tool.name);
  assert.deepEqual(calls, [
    { category: 'read', toolName: 'read_file', path },
    { category: 'read', toolName: 'read_file', path },
    { category: 'write', toolName: 'edit_file', path },
    { category: 'write', toolName: 'write_file', path },
    { category: 'shell', toolName: 'run_command', command: 'dotnet test' },
  ].map(args => ['native-1', 'studio_native_tool', args]));
});

test('ACP full user chat observes Core decisions and fails closed without a callback', async () => {
  const tool = { name: 'run_command', kind: 'execute', rawInput: { CommandLine: 'dotnet build' } };
  const calls = [];
  for (const allowed of [true, false]) {
    const decision = await acpFullPermission(tool, async (...args) => {
      calls.push(args);
      return { allowed, message: allowed ? 'allow_once' : '运行已暂停，本次操作未执行。' };
    }, false);
    assert.equal(decision, allowed ? 'one' : 'no');
  }
  assert.equal(calls.length, 2);
  assert.equal(await acpFullPermission(tool, undefined, false), 'no');
  assert.equal(await acpFullPermission(tool, undefined), 'no');
});

test('ACP full rejects malformed native reads locally', async () => {
  const calls = [];
  for (const rawInput of [{ Path: ' ' }, { Path: 'bad\0path' }, { Path: 'file.cs', StartLine: 3, EndLine: 2 }]) {
    assert.equal(await acpFullPermission({ name: 'read_file', kind: 'read', rawInput },
      async (...args) => { calls.push(args); return { allowed: true }; }), 'no');
  }
  assert.deepEqual(calls, []);
});

test('native peer tools honor full mode while keeping peer approval callbacks', async () => {

  for (const [extra, expected, policy, disabled] of [

    [{}, 'workspace-write', 'on-request', false],

    [{permissionMode:'full'}, 'danger-full-access', 'never', false],

    [{peerReply:true, peerNativeTools:true, permissionMode:'full'}, 'danger-full-access', 'untrusted', false],

    [{peerReply:true, peerReadOnly:true}, 'read-only', 'never', false],

    [{peerReply:true}, 'read-only', 'never', true],

  ]) {

    const approvals = [];

    const result = await codexTurn({ ...extra, cwd:process.cwd(), tools:[], signal:new AbortController().signal,

      requestTool: async (...args) => { approvals.push(args); return {allowed:true}; }

    }, 'check', async ({onRequest, onEvent}) => ({close(){}, async call(method, params) {

      if (method === 'thread/start') {

        assert.equal(params.sandbox, expected);

        assert.equal(params.approvalPolicy, policy);

        assert.equal(params.config['features.shell_tool'] === false, disabled);

        if (!disabled && expected !== 'read-only') {

          assert.equal(params.config['features.plugins'], undefined);

          assert.equal(params.config.mcp_servers, undefined);

        }

        return {thread:{id:'here'}};

      }

      for (const op of ['commandExecution','fileChange']) {

        const name = 'item/' + op + '/requestApproval';

        assert.equal((await onRequest(name,{threadId:'other'})).decision, 'decline');

        const verdict = await onRequest(name,{threadId:'here',itemId:op,command:'Get-Date',path:'example.txt'});

        assert.equal(verdict.decision, expected === 'read-only' ? 'decline' : 'accept');

      }

      onEvent('item/completed', {threadId:'here',item:{type:'agentMessage',text:'ok'}});

      onEvent('turn/completed', {threadId:'here',turn:{id:'turn',status:'completed'}});

    }}));

    assert.equal(result,'ok');

    assert.deepEqual(approvals.map(a=>a[2].category), expected === 'read-only' ? [] : ['shell','write']);

    const args=providers.dsh({...extra,executable:'dsh.exe'}).args;

    assert.equal(args.includes('read-only'), expected === 'read-only');

    assert.equal(args[args.indexOf('--permission-mode') + 1], expected);

  }

});



test('ACP grants the native shell to an enabled peer without mounting the user Hub', async () => {

  const calls = [];

  const result = await acpTurn({executable:'agy',timeoutMs:6000,peerReply:true,peerNativeTools:true,

    session:{handle:'bound',stateDirectory:process.cwd()},

    async requestTool(...args){ calls.push(args); return {allowed:true,message:'allow_once'}; }

  }, '我们开始 secret', new AbortController().signal, (_,args,options)=>{

    assert.equal(args.includes('--sandbox'),false);

    return spawn(process.execPath,[fileURLToPath(new URL('./acp-fixture.mjs',import.meta.url)),'peer-silent'],options);

  });

  assert.equal(result.text,'example.txt');

  assert.equal(calls.length,1);

  assert.equal(calls[0][1],'studio_native_tool');

  assert.equal(calls[0][2].category,'shell');

});

test('Codex policy matrix keeps peer full in danger-full-access with untrusted approval callbacks', () => {
  assert.deepEqual(codexPolicy({}), {
    isFull: false, limited: false, sandbox: 'workspace-write', approvalPolicy: 'on-request', disableShell: false,
  });
  assert.deepEqual(codexPolicy({ permissionMode: 'full' }), {
    isFull: true, limited: false, sandbox: 'danger-full-access', approvalPolicy: 'never', disableShell: false,
  });
  assert.deepEqual(codexPolicy({ permissionMode: 'fullTemporary' }), {
    isFull: true, limited: false, sandbox: 'danger-full-access', approvalPolicy: 'never', disableShell: false,
  });
  assert.deepEqual(codexPolicy({ peerReply: true, peerNativeTools: true, permissionMode: 'full' }), {
    isFull: true, limited: false, sandbox: 'danger-full-access', approvalPolicy: 'untrusted', disableShell: false,
  });
  assert.deepEqual(codexPolicy({ peerReply: true, peerNativeTools: true, permissionMode: 'fullTemporary' }), {
    isFull: true, limited: false, sandbox: 'danger-full-access', approvalPolicy: 'untrusted', disableShell: false,
  });
  assert.deepEqual(codexPolicy({ peerReply: true, peerNativeTools: true, permissionMode: 'auto' }), {
    isFull: false, limited: false, sandbox: 'workspace-write', approvalPolicy: 'on-request', disableShell: false,
  });
  assert.deepEqual(codexPolicy({ peerReply: true, peerReadOnly: true, permissionMode: 'full' }), {
    isFull: true, limited: true, sandbox: 'read-only', approvalPolicy: 'never', disableShell: false,
  });
  assert.deepEqual(codexPolicy({ peerReply: true, permissionMode: 'full' }), {
    isFull: true, limited: true, sandbox: 'read-only', approvalPolicy: 'never', disableShell: true,
  });
});

test('Codex extracts patch and fileChange target paths from all approval shapes', () => {
  const patch = [
    '*** Begin Patch',
    '*** Add File: C:\\Windows\\Temp\\s10-probe.txt',
    '+probe',
    '*** Update File: src/app.ts',
    '*** Move to: C:\\ProgramData\\moved.ts',
    '*** Delete File: D:\\repo\\old.txt',
    '*** End Patch',
  ].join('\n');
  assert.deepEqual(extractPatchPaths(patch), [
    'C:\\Windows\\Temp\\s10-probe.txt',
    'src/app.ts',
    'C:\\ProgramData\\moved.ts',
    'D:\\repo\\old.txt',
  ]);
  assert.deepEqual(extractPatchPaths('--- a/foo.txt\n+++ b/bar.txt\n'), ['foo.txt', 'bar.txt']);

  assert.deepEqual(
    extractFileApprovalPaths(
      { itemId: 'fc-1', reason: null, grantRoot: null },
      ['C:\\Windows\\Temp\\s10-probe.txt'],
      'D:\\repo',
    ),
    ['C:\\Windows\\Temp\\s10-probe.txt'],
  );
  assert.deepEqual(
    extractFileApprovalPaths(
      {
        fileChanges: {
          'C:\\Windows\\Temp\\legacy.txt': { type: 'add', content: 'x' },
          'rel.txt': { type: 'update', move_path: 'C:\\Windows\\System32\\evil.dll', unified_diff: '' },
        },
      },
      [],
      'D:\\repo',
    ),
    ['C:\\Windows\\Temp\\legacy.txt', join('D:\\repo', 'rel.txt'), 'C:\\Windows\\System32\\evil.dll'],
  );
});

test('Codex peer full turn enforces fileChange and command approvals via item/started path correlation', async () => {
  const requests = [];
  const denyWindows = async (callId, tool, args) => {
    requests.push({ callId, tool, args });
    if (args.category === 'write') {
      if (!args.path || /^c:\\windows(?:\\|$)/i.test(args.path.replace(/\//g, '\\')))
        return { allowed: false, message: '高危操作拦截：禁止写入系统目录。' };
      return { allowed: true, message: 'allow_once' };
    }
    if (args.category === 'shell' && /\bformat\s+c:/i.test(args.command ?? ''))
      return { allowed: false, message: '高危命令拦截' };
    return { allowed: true, message: 'allow_once' };
  };

  let startParams;
  const reply = await codexTurn({
    cwd: 'D:\\repo',
    tools: [],
    signal: new AbortController().signal,
    permissionMode: 'full',
    peerReply: true,
    peerNativeTools: true,
    requestTool: denyWindows,
  }, 'probe', async ({ onEvent, onRequest }) => ({
    close() {},
    async call(method, params) {
      if (method === 'thread/start') {
        startParams = params;
        return { thread: { id: 'thr-1' } };
      }
      assert.equal(method, 'turn/start');
      onEvent('turn/started', { threadId: 'thr-1', turn: { id: 'turn-1' } });

      // 1. Real codex 0.165.0 wire shape: item/started carries changes[].path; requestApproval has only itemId!
      onEvent('item/started', {
        threadId: 'thr-1', turnId: 'turn-1',
        item: {
          type: 'fileChange', id: 'fc-win', status: 'inProgress',
          changes: [{ path: 'C:\\Windows\\Temp\\s10-probe.txt', kind: { type: 'add' }, diff: 'probe\n' }],
        },
      });
      const winDecision = await onRequest('item/fileChange/requestApproval', {
        threadId: 'thr-1', turnId: 'turn-1', itemId: 'fc-win', startedAtMs: 1, reason: null, grantRoot: null,
      });
      assert.deepEqual(winDecision, { decision: 'decline' });

      // 2. Multi-file patch: safe file + C:\Windows\Temp file must be declined as a whole.
      onEvent('item/started', {
        threadId: 'thr-1', turnId: 'turn-1',
        item: {
          type: 'fileChange', id: 'fc-multi', status: 'inProgress',
          changes: [
            { path: 'D:\\repo\\ok.txt', kind: { type: 'add' }, diff: 'ok\n' },
            { path: 'D:\\repo\\move-src.txt', kind: { type: 'update', move_path: 'C:\\Windows\\Temp\\moved.txt' }, diff: '' },
          ],
        },
      });
      const multiDecision = await onRequest('item/fileChange/requestApproval', {
        threadId: 'thr-1', turnId: 'turn-1', itemId: 'fc-multi', startedAtMs: 2, reason: null, grantRoot: null,
      });
      assert.deepEqual(multiDecision, { decision: 'decline' });

      // 3. Safe workspace patch is accepted cleanly.
      onEvent('item/fileChange/patchUpdated', {
        threadId: 'thr-1', turnId: 'turn-1', itemId: 'fc-safe',
        changes: [{ path: 'D:\\repo\\safe.txt', kind: { type: 'add' }, diff: 'hi\n' }],
      });
      const safeDecision = await onRequest('item/fileChange/requestApproval', {
        threadId: 'thr-1', turnId: 'turn-1', itemId: 'fc-safe', startedAtMs: 3, reason: null, grantRoot: null,
      });
      assert.deepEqual(safeDecision, { decision: 'accept' });

      // 4. Missing-path approval fails closed via guardrail.
      const unknownDecision = await onRequest('item/fileChange/requestApproval', {
        threadId: 'thr-1', turnId: 'turn-1', itemId: 'fc-untracked', startedAtMs: 4, reason: null, grantRoot: null,
      });
      assert.deepEqual(unknownDecision, { decision: 'decline' });

      // 5. Command execution approval: destructive blocked, normal allowed, wrong thread declined.
      assert.deepEqual(await onRequest('item/commandExecution/requestApproval', {
        threadId: 'other-thread', itemId: 'cmd-0', command: 'dotnet test',
      }), { decision: 'decline' });
      assert.deepEqual(await onRequest('item/commandExecution/requestApproval', {
        threadId: 'thr-1', itemId: 'cmd-1', command: 'format c: /q',
      }), { decision: 'decline' });
      assert.deepEqual(await onRequest('item/commandExecution/requestApproval', {
        threadId: 'thr-1', itemId: 'cmd-2', command: 'dotnet test',
      }), { decision: 'accept' });

      onEvent('item/completed', { threadId: 'thr-1', item: { type: 'agentMessage', text: 'BLOCKED' } });
      onEvent('turn/completed', { threadId: 'thr-1', turn: { id: 'turn-1', status: 'completed' } });
      return {};
    },
  }));

  assert.equal(reply, 'BLOCKED');
  assert.equal(startParams.sandbox, 'danger-full-access');
  assert.equal(startParams.approvalPolicy, 'untrusted');
  assert.deepEqual(
    requests.map(r => [r.args.category, r.args.path ?? r.args.command ?? null]),
    [
      ['write', 'C:\\Windows\\Temp\\s10-probe.txt'],
      ['write', 'D:\\repo\\ok.txt'],
      ['write', 'D:\\repo\\move-src.txt'],
      ['write', 'C:\\Windows\\Temp\\moved.txt'],
      ['write', 'D:\\repo\\safe.txt'],
      ['write', null],
      ['shell', 'format c: /q'],
      ['shell', 'dotnet test'],
    ],
  );
});
