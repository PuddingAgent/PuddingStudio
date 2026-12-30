import { createProgress } from './cli-progress.mjs';
import { createInterface } from 'node:readline';
import { dirname, isAbsolute, join } from 'node:path';
import { mkdtemp, rm } from 'node:fs/promises';
import { providers } from './providers.mjs';
import { runTurn } from './process-turn.mjs';
import { openJournal, recoverReceipt } from './worker.mjs';
import { codexTurn } from './codex-turn.mjs';
import { streamSessionTurn } from './session-turn.mjs';
import { acpTurn } from './acp-turn.mjs';
import { listModels } from './model-catalog.mjs';

const frames = createInterface({ input: process.stdin });
const stop = new AbortController();
const send = value => process.stdout.write(JSON.stringify(value) + '\n');
const pending = new Map();
let started = false;
frames.on('close', () => stop.abort());
stop.signal.addEventListener('abort', () => {
  for (const waiter of pending.values()) waiter.reject(new Error('cli.interrupted'));
});

function requestTool(callId, name, args) {
  if (pending.has(callId)) throw new Error('cli.tool_denied');
  const waiter = Promise.withResolvers();
  pending.set(callId, waiter);
  send({ type: 'tool', callId, name, args });
  return waiter.promise.finally(() => pending.delete(callId));
}

function validateImages({ images, driver, userChat, peerReply, session }) {
  if (images === undefined) return;
  if (!Array.isArray(images)) throw new Error('cli.images_invalid');
  if (!images.length) return;
  const chat = userChat === true && !peerReply && !session?.taskAssignment;
  const assignment = !userChat && peerReply === true && session?.taskAssignment === true;
  if (!['codex', 'antigravity'].includes(driver) || (!chat && !assignment) || session?.taskDiscussion)
    throw new Error('cli.images_unsupported');
  if (images.length > 4 || images.some(img => typeof img?.path !== 'string' || !isAbsolute(img.path) ||
      img.path.includes('\0') || !['image/png', 'image/jpeg', 'image/webp', 'image/gif'].includes(img.mimeType)))
    throw new Error('cli.images_invalid');
}

async function execute(req) {
  const journal = openJournal(req.journal);
  try {
    const receipt = await recoverReceipt(req.operation, journal, async (text, signal) => {
      validateImages(req);
      // Only managed Chat sessions have a public stream. Legacy peer replies
      // can be private delivery envelopes and must pass through the host first.
      const start = performance.now();
      const report = frame => {
        if (!signal.aborted) send({...frame,turnId:req.operation});
      };
      const progress = req.progress && req.session ? createProgress(report) : undefined;
      if (progress) {
        const driver = {codex:'Codex',antigravity:'反重力',dsh:'DSH'}[req.driver] ?? 'CLI';
        report({type:'progress',delta:'CLI · ' + driver + ' · 正在连接\n'});
      }
      let length = 0;
      const onText = req.stream && req.session ? delta => {
        progress?.mark();
        progress?.flush();
        length += delta.length;
        if (length <= 16000 && !signal.aborted) send({ type: 'delta', turnId: req.operation, delta });
      } : undefined;
      async function managed(run) {
        try {
          const reply = await run();
          if (progress?.firstActivity != null && reply?.usage)
            reply.usage.firstActivityMs = Math.max(0,Math.round(progress.firstActivity - start));
          return req.session ? JSON.stringify(reply) : reply;
        } finally { progress?.finish(); }
      }
      if (req.driver === 'codex') {
        return managed(() => codexTurn({
          executable: req.executable, cwd: process.cwd(), signal, tools: req.tools, session: req.session, hubPipe: req.hubPipe,
          permissionMode: req.permissionMode, peerReply: req.peerReply, peerReadOnly: req.peerReadOnly, peerNativeTools: req.peerNativeTools,
          requestTool, onText, progress, images: req.images,
        }, text));
      }
      if (!Object.hasOwn(providers, req.driver)) throw new Error('cli.unsupported_driver');
      if (req.session && req.driver === 'antigravity') return managed(() => acpTurn({ ...req, requestTool, onText, progress }, text, signal));
      // Without a bound Hub session the plain-text launcher cannot carry images.
      // Keep the one-shot ACP client sandboxed and discard its private state.
      if (req.driver === 'antigravity' && req.images?.length) {
        const stateDirectory = await mkdtemp(join(dirname(req.journal), 'acp-'));
        try {
          const reply = await acpTurn({ ...req, userChat: false, session: { stateDirectory } }, text, signal);
          return reply.text;
        } finally { await rm(stateDirectory, { recursive: true, force: true }); }
      }

      if (req.session) return managed(() => streamSessionTurn({ ...req, onText, progress }, text, signal));
      const driver = providers[req.driver]({
        useDesktopAccount: req.desktopAccount, executable: req.executable,
        permissionMode: req.permissionMode, peerReply: req.peerReply, peerNativeTools: req.peerNativeTools,
      });
      if (req.executable) driver.file = req.executable;
      if (!isAbsolute(driver.file)) throw new Error('cli.launch_failed');
      return runTurn(driver, text, signal, req.timeoutMs, process.cwd());
    }, req.text, stop.signal);
    send({ type: 'receipt', ...receipt });
  } finally { journal.close(); frames.close(); process.stdin.destroy(); }
}
frames.on('line', line => {
  try {
    const req = JSON.parse(line);
    if (!started && req.type === 'models') {
      started = true;
      listModels(req).then(
        models => send({ type: 'models', models }),
        err => {
          const code = err?.killed || err?.code === 'ETIMEDOUT' ? 'cli.models_timeout'
            : err?.code === 'ENOENT' ? 'cli.executable_missing' : 'cli.models_failed';
          send({ type: 'models', models: {}, error: code });
        })
        .finally(() => { frames.close(); process.stdin.destroy(); });
    } else if (!started && req.type === 'start') {
      started = true;
      execute(req).catch(() => { process.exitCode = 1; frames.close(); process.stdin.destroy(); });
    } else if (req.type === 'decision') pending.get(req.callId)?.resolve(req);
  } catch { stop.abort(); frames.close(); process.stdin.destroy(); }
});
send({ type: 'ready' });
