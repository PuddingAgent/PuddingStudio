import assert from 'node:assert/strict';
import test from 'node:test';
import { spawn } from 'node:child_process';
import { createHash } from 'node:crypto';
import { EventEmitter, once } from 'node:events';
import { PassThrough } from 'node:stream';
import { createInterface } from 'node:readline';
import { mkdtemp, readFile, rm, writeFile } from 'node:fs/promises';
import { join } from 'node:path';
import { tmpdir } from 'node:os';
import { fileURLToPath } from 'node:url';
import { codexTurn } from '../../Tools/StudioCliAgents/codex-turn.mjs';
import { acpTurn } from '../../Tools/StudioCliAgents/acp-turn.mjs';

const worker = fileURLToPath(new URL('../../Tools/StudioCliAgents/hosted-turn.mjs', import.meta.url));
async function directory(t) {
  const dir = await mkdtemp(join(tmpdir(), 'studio-image-'));
  t.after(() => rm(dir, { recursive: true, force: true }));
  return dir;
}

for (const text of ['比较两张图片', '']) {
  test('Codex sends both local images in order with ' + (text ? 'text' : 'an image-only prompt'), async () => {
    const images = ['a.png', 'b.gif'].map(name => ({ path: join(tmpdir(), name) }));
    let sent;
    const result = await codexTurn({ executable: 'fake', cwd: tmpdir(), tools: [], images,
      signal: AbortSignal.timeout(3000) }, text, async ({ onEvent }) => ({
      close() {},
      async call(method, args) {
        if (method === 'thread/start') return { thread: { id: 'here' } };
        assert.equal(method, 'turn/start');
        sent = args.input;
        onEvent('item/completed', { threadId: 'here', item: { type: 'agentMessage', text: 'ok' } });
        onEvent('turn/completed', { threadId: 'here', turn: { id: 'turn', status: 'completed' } });
      },
    }));
    assert.equal(result, 'ok');
    assert.deepEqual(sent, [{ type: 'text', text: text || '请查看所附图片。' },
      ...images.map(img => ({ type: 'localImage', path: img.path }))]);
  });
}

function acpTransport(image, calls) {
  const child = Object.assign(new EventEmitter(), {
    stdin: new PassThrough(), stdout: new PassThrough(), stderr: new PassThrough(), kill() {},
  });
  const send = frame => child.stdout.write(JSON.stringify(frame) + '\n');
  createInterface({ input: child.stdin }).on('line', line => {
    const { id, method, params } = JSON.parse(line);
    calls.push({ method, params });
    if (method === 'initialize')
      send({ id, result: { protocolVersion: 1, agentCapabilities: { promptCapabilities: { image } } } });
    if (method === 'session/new') send({ id, result: { sessionId: 'photo' } });
    if (method === 'session/prompt') {
      send({ method: 'session/update', params: { sessionId: 'photo', update: {
        sessionUpdate: 'agent_message_chunk', content: { type: 'text', text: 'ok' } } } });
      send({ id, result: { stopReason: 'end_turn' } });
    }
  });
  return child;
}

for (const text of ['compare', '']) {
  test('ACP encodes image blocks in memory with ' + (text ? 'text' : 'no text'), async t => {
    const dir = await directory(t);
    const images = ['image/png', 'image/webp'].map((mimeType, i) => ({ path: join(dir, String(i)), mimeType }));
    for (const img of images) {
      const bytes = Buffer.from('private bytes ' + img.mimeType);
      img.sha256 = createHash('sha256').update(bytes).digest('hex');
      await writeFile(img.path, bytes);
    }
    const calls = [];
    const answer = await acpTurn({ session: { stateDirectory: dir }, timeoutMs: 3000, images },
      text, new AbortController().signal, () => acpTransport(true, calls));
    const prompt = calls.at(-1).params.prompt;
    assert.deepEqual(prompt, [...(text ? [{ type: 'text', text }] : []), ...images.map(({ mimeType }) =>
      ({ type: 'image', mimeType, data: Buffer.from('private bytes ' + mimeType).toString('base64') }))]);
    assert.equal(answer.text, 'ok');
    assert.ok(!JSON.stringify(answer).includes(prompt.at(-1).data));
  });
}

test('ACP requires an explicit boolean image capability before reading or opening a session', async () => {
  for (const image of [undefined, false, 'true']) {
    const calls = [];
    await assert.rejects(acpTurn({ session: { stateDirectory: tmpdir() }, timeoutMs: 3000,
      images: [{ path: 'does-not-exist' }] }, '', new AbortController().signal,
    () => acpTransport(image, calls)), { message: 'cli.images_unsupported' });
    assert.deepEqual(calls.map(c => c.method), ['initialize']);
  }
});

for (const [reason, size, count] of [
  ['a changed second image', 32, 2],
  ['an empty image', 0, 1],
  ['an oversized image', 10 * 1024 * 1024 + 1, 1],
  ['a turn over 20 MiB', 7 * 1024 * 1024, 3],
]) {
  test('ACP rejects ' + reason + ' without sending a partial prompt', async t => {
    const dir = await directory(t);
    const calls = [];
    const bytes = Buffer.alloc(size, 1);
    const img = { path: join(dir, 'image.png'), mimeType: 'image/png',
      sha256: createHash('sha256').update(bytes).digest('hex') };
    await writeFile(img.path, bytes);
    const images = Array(count).fill(img);
    if (count === 2) images[1] = { ...img, sha256: '0'.repeat(64) };
    await assert.rejects(acpTurn({ session: { stateDirectory: dir }, timeoutMs: 3000, images },
      'read', new AbortController().signal, () => acpTransport(true, calls)), { message: 'cli.images_invalid' });
    assert.deepEqual(calls.map(c => c.method), ['initialize', 'session/new']);
  });
}

const valid = { artifactId: 'vision-' + '0'.repeat(32), path: join(tmpdir(), 'secret.png'), mimeType: 'image/png' };
for (const [driver, images, reason, label, scope = {}] of [
  ['codex', [valid], 'cli.images_unsupported', 'workflow', { userChat: false }],
  ['antigravity', [valid], 'cli.images_unsupported', 'unbound origin', { userChat: undefined }],
  ['codex', [valid], 'cli.images_unsupported', 'peer turn', { peerReply: true }],
  ['antigravity', [valid], 'cli.images_unsupported', 'assignment', { session: { taskAssignment: true } }],
  ['codex', [valid], 'cli.images_unsupported', 'discussion', { session: { taskDiscussion: true } }],
  ['dsh', [valid], 'cli.images_unsupported', 'DSH'],
  ['other', [valid], 'cli.images_unsupported', 'unknown driver'],
  ['codex', {}, 'cli.images_invalid', 'non-array'],
  ['codex', [{ ...valid, path: '../secret' }], 'cli.images_invalid', 'relative path'],
  ['antigravity', [{ ...valid, mimeType: 'text/plain' }], 'cli.images_invalid', 'bad MIME'],
  ['codex', Array(5).fill(valid), 'cli.images_invalid', 'too many images'],
]) {
  test('hosted worker rejects ' + label + ' without invoking a client or journaling paths', async t => {
    const journal = join(await directory(t), 'receipt.sqlite');
    const child = spawn(process.execPath, [worker], { windowsHide: true, timeout: 5000 });
    const closed = once(child, 'close');
    const lines = createInterface({ input: child.stdout })[Symbol.asyncIterator]();
    assert.equal(JSON.parse((await lines.next()).value).type, 'ready');
    child.stdin.write(JSON.stringify({ type: 'start', driver, operation: 'op', journal, userChat: true, ...scope, text: '', images }) + '\n');
    const result = JSON.parse((await lines.next()).value);
    child.stdin.end();
    assert.equal((await closed)[0], 0);
    assert.equal(result.reason, reason);
    assert.equal(result.state, 'failed');
    assert.equal((await readFile(journal)).includes('secret.png'), false);
  });
}
