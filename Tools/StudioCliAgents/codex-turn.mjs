import { connect } from '../CodexPlugins/plugins/chat-http/app-server.mjs';
import { hubMount } from './pudding-hub.mjs';
import { constants } from 'node:fs';
import { copyFile, realpath, stat } from 'node:fs/promises';
import { basename, join, toNamespacedPath } from 'node:path';
import { setTimeout as delay } from 'node:timers/promises';

function rolloutPath(directory, id) {
  if (!/^[0-9a-f]{8}(?:-[0-9a-f]{4}){3}-[0-9a-f]{12}$/i.test(id)) throw new Error('cli.invalid_session');
  return join(directory, 'rollout-' + id + '.jsonl');
}

// The signed-in Codex home is shared. Materialize only a fixed bootstrap marker there. Before
// sending any Studio history or user text, reopen the new thread on its private rollout path.
async function initializeRollout(connection, options, dynamicTools, directory, signal, open) {
  const seed = await open(connection);
  const abort = () => seed.close();
  signal.addEventListener('abort', abort, { once: true });
  try {
    signal.throwIfAborted();
    const { thread } = await seed.call('thread/start', { ...options, dynamicTools, ephemeral: false, historyMode: 'legacy' });
    const path = rolloutPath(directory, thread.id);
    if (!thread.path || !basename(thread.path).endsWith('-' + thread.id + '.jsonl')) throw new Error('cli.invalid_session');
    await seed.call('thread/inject_items', { threadId: thread.id, items: [
      { type: 'message', role: 'developer', content: [{ type: 'input_text', text: 'PuddingStudio' }] }
    ] });
    await seed.call('thread/unsubscribe', { threadId: thread.id });
    for (let i = 0; i < 40; i++) {
      const info = await stat(thread.path).catch(error => { if (error.code !== 'ENOENT') throw error; });
      if (info?.isFile() && info.size > 0) {
        await copyFile(thread.path, path, constants.COPYFILE_EXCL);
        return thread.id;
      }
      await delay(50, undefined, { signal });
    }
    throw new Error('cli.rollout_unavailable');
  } finally { signal.removeEventListener('abort', abort); seed.close(); }
}

// The transport is private to this operation. Only the final public assistant item crosses it.
export async function codexTurn({ executable, cwd, tools, requestTool, signal, session, hubPipe, onText }, text, open = connect) {
  let threadId, finalText, modelId;
  let prompting = false, answerId, turnId;
  let sample, completedTurn, firstTextMs = null;
  const start = performance.now();
  const end = Promise.withResolvers();
  end.promise.catch(() => {});
  const fail = code => end.reject(new Error(code));
  const connection = { executable, cwd,
    ...(session && { args: ['-c', 'sqlite_home=' + JSON.stringify(session.stateDirectory), 'app-server', '--listen', 'stdio://'] }) };
  const rpc = await open({
    ...connection, onClose: () => fail('cli.interrupted'),
    onEvent(method, params) {
      if (!prompting || !threadId || params.threadId !== threadId) return;
      if (method === 'turn/started') turnId = params.turn?.id;
      if (turnId && (params.turnId ?? params.turn?.id ?? turnId) !== turnId) return;
      if (method === 'thread/tokenUsage/updated') sample = params;
      if (method === 'item/started' && params.item?.type === 'agentMessage')
        answerId = ['final_answer', 'finalAnswer'].includes(params.item.phase) ? params.item.id : undefined;
      if (method === 'item/agentMessage/delta' && answerId && params.itemId === answerId &&
          typeof params.delta === 'string' && params.delta) {
        firstTextMs ??= Math.round(performance.now() - start);
        onText?.(params.delta);
      }
      if (method === 'item/completed' && params.item?.type === 'agentMessage' &&
          params.item.phase !== 'commentary') {
        finalText = params.item.text;
        answerId = undefined;
      }
      if (method === 'turn/completed') {
        completedTurn = params.turn.id;
        if (params.turn.status === 'completed' && finalText?.trim() && finalText.length <= 16000)
          end.resolve(finalText.trim());
        else fail(/unauthorized|not.logged.in|401|authentication required/i.test(params.turn.error?.message ?? '')
          ? 'cli.auth_required' : 'cli.turn_failed');
      }
    },
    async onRequest(method, params) {
      if (method !== 'item/tool/call' || !threadId || params.threadId !== threadId ||
          !tools.includes(params.tool) || params.namespace) throw new Error('cli.tool_denied');
      const result = await requestTool(params.callId, params.tool, params.arguments);
      return { success: result.allowed, contentItems: [{ type: 'inputText', text: result.message }] };
    },
  }).catch(() => { throw new Error('cli.unavailable'); });
  const abort = () => rpc.close();
  signal.addEventListener('abort', abort, { once: true });
  try {
    signal.throwIfAborted();
    const hubServers = hubPipe ? { puddinghub: hubMount(hubPipe) } : {};
    const options = {
      cwd, sandbox: 'read-only', approvalPolicy: 'never', ...(session?.model && { model: session.model }),
      config: { 'features.shell_tool': false, 'features.apps': false, 'features.plugins': false,
        mcp_servers: hubServers },
    };
    const dynamicTools = tools.map(name => ({ type: 'function', name,
        description: name === 'studio_save_note' ? 'Save a note in this task worktree after user approval.' :
          'Read the current Studio turn and task identity after user approval.',
        inputSchema: { type: 'object', additionalProperties: false,
          properties: name === 'studio_save_note' ? { text: { type: 'string', maxLength: 2048 } } : {},
          required: name === 'studio_save_note' ? ['text'] : [] } }));
    if (session) {
      threadId = session.handle ?? await initializeRollout(connection, options, dynamicTools, session.stateDirectory, signal, open);
      const path = rolloutPath(session.stateDirectory, threadId);
      const { thread, model } = await rpc.call('thread/resume', { ...options, threadId, path });
      modelId = model ?? session.model;
      if (thread.id !== threadId || !thread.path ||
          toNamespacedPath(await realpath(thread.path)) !== toNamespacedPath(await realpath(path)))
        throw new Error('cli.unbound_rollout');
    } else {
      const { thread } = await rpc.call('thread/start', { ...options, dynamicTools, ephemeral: true });
      threadId = thread.id;
    }
    sample = undefined; // Discard usage replayed during resume.
    prompting = true;
    await rpc.call('turn/start', { threadId, input: [{ type: 'text', text }] });
    const reply = await end.promise;
    if (!session) return reply;
    const snapshot = sample?.turnId === completedTurn ? sample?.tokenUsage : undefined;
    const usage = snapshot?.last; // .total includes every prior request in the thread.
    return { handle: threadId, text: reply, modelId, usage: {
      contextWindowTokens: snapshot?.modelContextWindow ?? null,
      contextUsedTokens: usage?.totalTokens ?? usage?.inputTokens ?? null,
      contextSource: 'request', inputTokens: usage?.inputTokens ?? null,
      outputTokens: usage?.outputTokens ?? null, cacheReadTokens: usage?.cachedInputTokens ?? null,
      cacheCreationTokens: usage?.cacheWriteInputTokens ?? null, firstTextMs,
      elapsedMs: Math.round(performance.now() - start), inputIncludesCache: true } };
  } finally { signal.removeEventListener('abort', abort); rpc.close(); }
}
