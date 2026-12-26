import { toolCategory, toolExitCode } from './cli-progress.mjs';
import { readFile, writeFile } from 'node:fs/promises';
import { join, isAbsolute } from 'node:path';
import { providers } from './providers.mjs';
import { runTurn } from './process-turn.mjs';
import { hubMount } from './pudding-hub.mjs';
import { dshModels } from './model-catalog.mjs';

const count = value => Number.isSafeInteger(value) && value >= 0 ? value : null;

// DSH reports per-step uncached input and separate cache reads/writes.
export function dshOutput(clock = performance, modelId, onText, expectedHandle, progress) {
  const start = clock.now(), steps = new Map();
  let handle, text, firstTextMs = null;
  function onLine(line) {
    if (!line.trim()) return;
    const o = JSON.parse(line);
    if (['session', 'status', 'final'].includes(o.type) && (o.type === 'session' || !o.sessionId || o.sessionId === handle)) {
      const reported = o.modelId ?? o.model?.id ?? o.model;
      if (typeof reported === 'string' && reported.trim()) modelId = reported.trim();
    }
    if (o.type === 'session') {
      if ((handle && o.sessionId !== handle) || (expectedHandle && o.sessionId !== expectedHandle))
        throw new Error('cli.invalid_session');
      handle = o.sessionId;
    }
    if (!handle || (o.sessionId && o.sessionId !== handle)) return;
    if (progress) {
      if (o.type === 'status') {
        const label = {turn_start:'开始处理',step_start:'开始执行',step_end:'执行结束',turn_end:'处理结束'}[o.phase];
        if (label) progress.note('progress', (Number.isInteger(o.step) ? '第 ' + o.step + ' 步 · ' : '') + label + '\n');
      } else if (o.type === 'tool_call') {
        progress.start(o.callId,o.tool,toolCategory(o.tool),o.input);
      } else if (o.type === 'tool_result') {
        const code = o.exitCode ?? o.exit_code ?? o.result?.exitCode ?? o.result?.exit_code;
        progress.end(o.callId,toolExitCode(code,o.status !== 'completed'),o.error?.message || o.result || o.error,o.durationMs);
      }
    }
    if (o.type === 'text' && typeof o.text === 'string' && o.text) {
      firstTextMs ??= Math.round(clock.now() - start);
      onText?.(o.text);
    }
    if (o.type === 'status' && (!o.sessionId || o.sessionId === handle) && (o.usage || o.phase === 'step_end'))
      steps.set(JSON.stringify([o.turn, o.step]), o.usage ?? {});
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
    // Only the final step approximates the prompt still in context. Costs cover all steps.
    const last = [...steps.values()].at(-1);
    const parts = [last?.inputTokens, last?.cacheReadTokens, last?.cacheWriteTokens, last?.outputTokens].map(count);
    const contextUsedTokens = parts.includes(null) ? null : parts.reduce((sum, n) => sum + n, 0);
    const modelName = Object.hasOwn(dshModels, modelId) ? dshModels[modelId] : undefined;
    return { handle, text: text.trim(), modelId, modelName, usage: {
      contextUsedTokens, contextSource: 'request',
      inputTokens: [input, read, write].includes(null) ? null : input + read + write,
      outputTokens: total('outputTokens'), cacheReadTokens: read,
      cacheCreationTokens: write, firstTextMs, elapsedMs: Math.round(clock.now() - start), inputIncludesCache: true } };
  }
  return { onLine, readReply };
}

// Keep one agent-default-model entry, including the desktop account's provider.
export function dshModelPatch(account, selection) {
  const modelLine = /^(    model: )([^\r\n]+)$/m;
  const current = account.match(modelLine)?.[2].trim();
  if (!selection) return { patch: account, modelId: current };
  const line = '    model: ' + JSON.stringify(selection);
  const patch = current ? account.replace(modelLine, () => line)
    : [account, '- id: agent-default-model', '  config:', line].join('\n');
  return { patch, modelId: selection };
}

export async function streamSessionTurn(req, text, signal, exec = runTurn) {
  const { session } = req;
  if (!isAbsolute(session.stateDirectory)) throw new Error('cli.invalid_session');
  const driver = providers[req.driver]({
    executable: req.executable, useDesktopAccount: req.desktopAccount,
    permissionMode: req.permissionMode, peerReply: req.peerReply, peerNativeTools: req.peerNativeTools,
  });
  if (req.executable) driver.file = req.executable;
  if (!isAbsolute(driver.file)) throw new Error('cli.launch_failed');
  if (req.driver === 'dsh') {
    const patch = join(session.stateDirectory, 'session.yml');
    const patchIndex = driver.args.indexOf('--patch');
    const account = patchIndex < 0 ? '' : await readFile(driver.args[patchIndex + 1], 'utf8');
    const selected = dshModelPatch(account, session.model);
    const lines = [selected.patch, '- id: session-persistence-jsonl', '  config:',
      '    root: ' + JSON.stringify(join(session.stateDirectory, 'sessions'))];
    if (req.hubPipe) {
      const mount = hubMount(req.hubPipe, session);
      lines.push('- insert:', '    - id: pudding-studio-hub', '      name: "@deepseek-ai/dsh-mcp-client"', '      config:',
        '        serverName: puddinghub', '        transport: stdio', '        command: ' + JSON.stringify(mount.command),
        '        args: ' + JSON.stringify(mount.args));
    }
    await writeFile(patch, lines.join('\n'));
    if (patchIndex < 0) driver.args.splice(driver.args.indexOf('--profile') + 2, 0, '--patch', patch);
    else driver.args[patchIndex + 1] = patch;
    driver.args.splice(-1, 0, '--json', ...(session.handle ? ['--session-id', session.handle] : []));
    return exec(Object.assign(driver, dshOutput(performance, selected.modelId, req.onText, session.handle, req.progress)),
      text, signal, req.timeoutMs, process.cwd());
  } else throw new Error('cli.unsupported_driver');
}
