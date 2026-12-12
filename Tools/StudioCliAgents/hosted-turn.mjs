import { createInterface } from 'node:readline';
import { isAbsolute } from 'node:path';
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

async function execute(req) {
  const journal = openJournal(req.journal);
  try {
    const receipt = await recoverReceipt(req.operation, journal, async (text, signal) => {
      if (req.driver === 'codex') {
        const reply = await codexTurn({ executable: req.executable, cwd: process.cwd(), signal, tools: req.tools, session: req.session, hubPipe: req.hubPipe,
          requestTool(callId, name, args) {
            if (pending.has(callId)) throw new Error('cli.tool_denied');
            const waiter = Promise.withResolvers();
            pending.set(callId, waiter);
            send({ type: 'tool', callId, name, args });
            return waiter.promise.finally(() => pending.delete(callId));
          } }, text);
        return req.session ? JSON.stringify(reply) : reply;
      }
      if (!Object.hasOwn(providers, req.driver)) throw new Error('cli.unsupported_driver');
      if (req.session && req.driver === 'antigravity') return JSON.stringify(await acpTurn(req, text, signal));
      if (req.session) return JSON.stringify(await streamSessionTurn(req, text, signal));
      const driver = providers[req.driver]({ useDesktopAccount: req.desktopAccount, executable: req.executable });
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
      listModels(req).then(models => send({ type: 'models', models }), () => send({ type: 'models', models: {} }))
        .finally(() => { frames.close(); process.stdin.destroy(); });
    } else if (!started && req.type === 'start') {
      started = true;
      execute(req).catch(() => { process.exitCode = 1; frames.close(); process.stdin.destroy(); });
    } else if (req.type === 'decision') pending.get(req.callId)?.resolve(req);
  } catch { stop.abort(); frames.close(); process.stdin.destroy(); }
});
send({ type: 'ready' });
