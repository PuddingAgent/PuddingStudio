import { spawn } from 'node:child_process';
import { createInterface } from 'node:readline';
import { setTimeout as delay } from 'node:timers/promises';

// A private ACP process per turn. session/load plays back history through the same update
// channel: start collecting public text only after load completes and our prompt is submitted.
export async function acpTurn(req, text, signal, open = spawn) {
  signal.throwIfAborted();
  const start = performance.now(), pending = new Map();
  const child = open(req.executable, ['acp', '--stdio', '--sandbox', '--gemini-dir', req.session.stateDirectory,
    '--app-data-dir', 'session-state'], { cwd: process.cwd(), windowsHide: true, stdio: ['pipe', 'pipe', 'ignore'] });
  const lines = createInterface({ input: child.stdout });
  let next = 0, handle, collecting = false, reply = '', bytes = 0, firstTextMs = null, failure;
  const send = message => child.stdin.write(JSON.stringify({ jsonrpc: '2.0', ...message }) + '\n');
  function stop(reason) {
    failure ??= new Error(reason);
    for (const waiter of pending.values()) waiter.reject(failure);
    pending.clear();
    child.kill();
  }
  const abort = () => stop('cli.interrupted');
  const timer = setTimeout(() => stop('cli.timeout'), req.timeoutMs);
  signal.addEventListener('abort', abort, { once: true });
  child.on('error', () => stop('cli.launch_failed'));
  child.on('exit', () => stop('cli.interrupted'));
  child.stdin.on('error', () => stop('cli.interrupted'));
  function call(method, params) {
    if (failure) throw failure;
    const id = ++next;
    const waiter = Promise.withResolvers();
    pending.set(id, waiter);
    send({ method, params, id });
    return waiter.promise;
  }
  lines.on('line', line => {
    if (line.length > 2_000_000) return stop('cli.output_limit');
    let frame;
    try { frame = JSON.parse(line); } catch { return stop('cli.invalid_reply'); }
    if (frame.method && frame.id != null) {
      // The independently hosted ACP driver exposes no client file, terminal, or approval capability.
      if (frame.method === 'session/request_permission')
        send({ id: frame.id, result: { outcome: { outcome: 'cancelled' } } });
      else send({ id: frame.id, error: { code: -32601, message: 'Unavailable' } });
    } else if (frame.method === 'session/update' && collecting && frame.params?.sessionId === handle) {
      const u = frame.params.update;
      if (u?.sessionUpdate === 'agent_message_chunk' && u.content?.type === 'text' && u.content.text) {
        bytes += Buffer.byteLength(u.content.text);
        if (bytes > 64_000) return stop('cli.output_limit');
        firstTextMs ??= Math.round(performance.now() - start);
        reply += u.content.text;
      }
    } else if (pending.has(frame.id)) {
      const waiter = pending.get(frame.id);
      pending.delete(frame.id);
      if (frame.error) waiter.reject(new Error('cli.acp_request_failed'));
      else waiter.resolve(frame.result);
    }
  });
  try {
    const init = await call('initialize', { protocolVersion: 1, clientCapabilities: {} });
    if (init.protocolVersion !== 1) throw new Error('cli.unsupported_protocol');
    const options = { cwd: process.cwd(), mcpServers: [] };
    let opened;
    if (req.session.handle) {
      handle = req.session.handle;
      opened = await call('session/load', { ...options, sessionId: handle });
    } else {
      opened = await call('session/new', options);
      handle = opened.sessionId;
      if (!handle) throw new Error('cli.invalid_reply');
    }
    const model = req.session.model ?? opened.models?.currentModelId;
    // The model catalog can be briefly unavailable during ACP startup. Setting the same
    // model is idempotent, and no prompt has been submitted at this point.
    if (model) {
      for (let attempt = 0; ; attempt++) {
        try { await call('session/set_model', { sessionId: handle, modelId: model }); break; }
        catch (error) {
          if (failure || error.message !== 'cli.acp_request_failed') throw error;
          if (attempt === 2) throw new Error('cli.model_unavailable');
          await delay(500 * (2 ** attempt), undefined, { signal });
        }
      }
    }
    collecting = true;
    const result = await call('session/prompt', { sessionId: handle, prompt: [{ type: 'text', text }] });
    if (result.stopReason !== 'end_turn' || !reply.trim() || reply.length > 16000) throw new Error('cli.no_successful_result');
    if (!result.usage && /^⚠\s*failed to construct executor:/i.test(reply.trim())) throw new Error('cli.model_unavailable');
    const u = result.usage ?? {};
    const number = v => Number.isSafeInteger(v) && v >= 0 ? v : null;
    const input = number(u.inputTokens), read = number(u.cachedReadTokens), write = number(u.cachedWriteTokens);
    const output = number(u.outputTokens), total = number(u.totalTokens);
    const separate = [input, read, write, output, total].every(v => v !== null) && total === input + read + write + output;
    return { handle, text: reply.trim(), usage: { inputTokens: separate ? input + read + write : input, outputTokens: output,
      cacheReadTokens: number(u.cachedReadTokens), cacheCreationTokens: number(u.cachedWriteTokens),
      firstTextMs, elapsedMs: Math.round(performance.now() - start), inputIncludesCache: separate } };
  } finally {
    collecting = false;
    clearTimeout(timer);
    signal.removeEventListener('abort', abort);
    lines.close();
    child.stdin.end();
    child.kill();
  }
}
