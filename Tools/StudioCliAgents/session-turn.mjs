import { readFile, writeFile } from 'node:fs/promises';
import { join, isAbsolute } from 'node:path';
import { providers } from './providers.mjs';
import { runTurn } from './process-turn.mjs';
import { hubMount } from './pudding-hub.mjs';

const count = value => Number.isSafeInteger(value) && value >= 0 ? value : null;

// DSH reports per-step uncached input and separate cache reads/writes.
export function dshOutput(clock = performance) {
  const start = clock.now(), steps = new Map();
  let handle, text, firstTextMs = null;
  function onLine(line) {
    if (!line.trim()) return;
    const o = JSON.parse(line);
    if (o.type === 'session') handle = o.sessionId;
    if (o.type === 'text' && o.text && firstTextMs === null) firstTextMs = Math.round(clock.now() - start);
    if (o.type === 'status' && o.usage) steps.set(JSON.stringify([o.turn, o.step]), o.usage);
    if (o.type === 'final' && o.reason?.kind === 'completed' && o.sessionId === handle) text = o.text;
  }
  function total(field) {
    let n = 0;
    for (const step of steps.values()) {
      if (count(step[field]) === null) return null;
      n += step[field];
    }
    return steps.size ? n : null;
  }
  function readReply() {
    if (!handle || !text?.trim() || text.length > 16000) throw new Error('cli.invalid_reply');
    const read = total('cacheReadTokens'), write = total('cacheWriteTokens'), input = total('inputTokens');
    return { handle, text: text.trim(), usage: {
      inputTokens: [input, read, write].includes(null) ? null : input + read + write,
      outputTokens: total('outputTokens'), cacheReadTokens: read,
      cacheCreationTokens: write, firstTextMs, elapsedMs: Math.round(clock.now() - start), inputIncludesCache: true } };
  }
  return { onLine, readReply };
}

export async function streamSessionTurn(req, text, signal) {
  const { session } = req;
  if (!isAbsolute(session.stateDirectory)) throw new Error('cli.invalid_session');
  const driver = providers[req.driver]({ executable: req.executable, useDesktopAccount: req.desktopAccount });
  if (req.executable) driver.file = req.executable;
  if (!isAbsolute(driver.file)) throw new Error('cli.launch_failed');
  if (req.driver === 'dsh') {
    const patch = join(session.stateDirectory, 'session.yml');
    const patchIndex = driver.args.indexOf('--patch');
    const account = patchIndex < 0 ? '' : await readFile(driver.args[patchIndex + 1], 'utf8');
    const lines = [account, '- id: session-persistence-jsonl', '  config:',
      '    root: ' + JSON.stringify(join(session.stateDirectory, 'sessions'))];
    if (req.hubPipe) {
      const mount = hubMount(req.hubPipe);
      lines.push('- insert:', '    - id: pudding-studio-hub', '      name: "@deepseek-ai/dsh-mcp-client"', '      config:',
        '        serverName: puddinghub', '        transport: stdio', '        command: ' + JSON.stringify(mount.command),
        '        args: ' + JSON.stringify(mount.args));
    }
    if (session.model) lines.push('- id: agent-default-model', '  config:', '    model: ' + JSON.stringify(session.model));
    await writeFile(patch, lines.join('\n'));
    if (patchIndex < 0) driver.args.splice(driver.args.indexOf('--profile') + 2, 0, '--patch', patch);
    else driver.args[patchIndex + 1] = patch;
    driver.args.splice(-1, 0, '--json', ...(session.handle ? ['--session-id', session.handle] : []));
  } else throw new Error('cli.unsupported_driver');
  return runTurn(Object.assign(driver, dshOutput()), text, signal, req.timeoutMs, process.cwd());
}
