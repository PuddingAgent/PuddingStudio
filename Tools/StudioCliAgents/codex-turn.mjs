import { codexActivity } from './cli-progress.mjs';
import { connect } from '../CodexPlugins/plugins/chat-http/app-server.mjs';
import { hubMount, hubToolNames } from './pudding-hub.mjs';
import { constants } from 'node:fs';
import { copyFile, realpath, stat } from 'node:fs/promises';
import { basename, isAbsolute, join, resolve, toNamespacedPath } from 'node:path';
import { setTimeout as delay } from 'node:timers/promises';

function rolloutPath(directory, id) {
  if (!/^[0-9a-f]{8}(?:-[0-9a-f]{4}){3}-[0-9a-f]{12}$/i.test(id)) throw new Error('cli.invalid_session');
  return join(directory, 'rollout-' + id + '.jsonl');
}

// Empirically verified on codex-cli 0.165.0:
// Under sandbox='danger-full-access', approvalPolicy='on-request' never emits requestApproval
// callbacks (turn_context has permission_profile disabled). Delegated native peers in full mode
// therefore use approvalPolicy='untrusted' to keep danger-full-access without sandbox friction
// while still routing every fileChange/commandExecution through Core's EvaluateNativeToolGuardrail.
export function codexPolicy({ permissionMode = 'auto', peerReply = false, peerReadOnly = false, peerNativeTools = false, taskAssignment = false } = {}) {
  if (taskAssignment || permissionMode.startsWith('task-')) {
    const write = taskAssignment && peerReply && peerNativeTools && permissionMode === 'task-worktree';
    const read = taskAssignment && peerReply && peerReadOnly && permissionMode === 'task-readonly';
    return { isFull: false, limited: true, sandbox: write ? 'workspace-write' : 'read-only',
      approvalPolicy: write || read ? 'untrusted' : 'never', disableShell: !write && !read };
  }
  const isFull = permissionMode === 'full' || permissionMode === 'fullTemporary';
  const limited = Boolean(peerReply && !peerNativeTools);
  const sandbox = limited ? 'read-only' : isFull ? 'danger-full-access' : 'workspace-write';
  const approvalPolicy = limited ? 'never' : isFull ? (peerReply ? 'untrusted' : 'never') : 'on-request';
  const disableShell = limited && !peerReadOnly;
  return { isFull, limited, sandbox, approvalPolicy, disableShell };
}

// Codex sends either argv or its shell-quoted rendering. Decode exactly one
// wrapper, including doubled Windows backslashes, never a commandActions summary.
function renderedArgv(line) {
  const words = [];
  const word = /(?:[^\s"'\\]+|'[^']*'|"(?:[^"\\]|\\.)*"|\\.)+/gy;
  let at = 0;
  while (at < line.length) {
    if (/[ \t]/.test(line[at])) { at++; continue; }
    word.lastIndex = at;
    const token = word.exec(line)?.[0];
    if (!token) return;
    words.push(token.replace(/'([^']*)'|"((?:[^"\\]|\\.)*)"|\\(.)/g, (_, single, double, escaped) =>
      single ?? double?.replace(/\\(["\\$\x60])/g, '$1') ?? escaped));
    at = word.lastIndex;
  }
  return words;
}

export function assignmentCommand(command) {
  if (typeof command === 'string') {
    if (command.length > 32768) return;
    if (!/^\s*["']?(?:[^\r\n]*[\\/])?(?:pwsh|powershell|bash|sh)(?:\.exe)?["']?\s+-/i.test(command)) return command;
    command = renderedArgv(command);
  }
  if (!Array.isArray(command) || !command.every(arg => typeof arg === 'string')) return;
  const [file, ...args] = command;
  const executable = (file ?? '').replaceAll('\\', '/');
  const name = basename(executable);
  if (executable !== name &&
      !/^([a-z]:\/(?:Users\/[^/]+\/AppData\/Local\/Microsoft\/WindowsApps|Program Files\/PowerShell\/[\d.]+|Windows\/System32\/WindowsPowerShell\/v1\.0)\/(?:pwsh|powershell)\.exe|\/(?:usr\/(?:local\/)?)?bin\/(?:pwsh|bash|sh))$/i.test(executable))
    return;
  if (/^(?:pwsh|powershell)(?:\.exe)?$/i.test(name) &&
      args.slice(0, -2).every(arg => /^-(?:NoProfile|NonInteractive|NoLogo)$/i.test(arg)) &&
      /^-command$/i.test(args.at(-2))) return args.at(-1);
  if (/^(?:ba)?sh$/.test(name) && args.length === 2 && /^-l?c$/.test(args[0])) return args[1];
  if (/^(?:(?:pwsh|powershell)(?:\.exe)?|(?:ba)?sh)$/i.test(name)) return;
  if (command.every(arg => arg && !/[\s"';&|<>]/.test(arg))) return command.join(' ');
}

export function extractPatchPaths(text) {
  if (typeof text !== 'string' || !text.trim()) return [];
  const found = [];
  for (const rawLine of text.split(/\r?\n/)) {
    const line = rawLine.trim();
    const codexHeader = /^\*\*\*\s+(?:Add|Update|Delete)\s+File:\s+(.+)$/i.exec(line)
      ?? /^\*\*\*\s+Move\s+to:\s+(.+)$/i.exec(line);
    if (codexHeader) {
      found.push(codexHeader[1].trim());
      continue;
    }
    const diffHeader = /^(?:\+\+\+|---)\s+(.+)$/.exec(line);
    if (diffHeader) {
      let candidate = diffHeader[1].trim().split('\t')[0].trim();
      if (candidate === '/dev/null') continue;
      if (/^[ab]\//.test(candidate)) candidate = candidate.slice(2);
      if (candidate) found.push(candidate);
    }
  }
  return found;
}

function extractItemChangePaths(changes) {
  if (!Array.isArray(changes)) return [];
  const paths = [];
  for (const change of changes) {
    if (!change || typeof change !== 'object') continue;
    if (typeof change.path === 'string' && change.path.trim()) paths.push(change.path.trim());
    if (typeof change.move_path === 'string' && change.move_path.trim()) paths.push(change.move_path.trim());
    if (typeof change.kind?.move_path === 'string' && change.kind.move_path.trim()) paths.push(change.kind.move_path.trim());
    for (const move of [change.movePath, change.kind?.movePath])
      if (typeof move === 'string' && move.trim()) paths.push(move.trim());
    if (typeof change.diff === 'string') paths.push(...extractPatchPaths(change.diff));
  }
  return paths;
}

function normalizeCandidatePath(raw, cwd) {
  if (typeof raw !== 'string') return null;
  const trimmed = raw.trim().replace(/^["']|["']$/g, '');
  if (!trimmed) return null;
  if (/^[a-zA-Z]:[\\/]/.test(trimmed) || trimmed.startsWith('\\\\') || isAbsolute(trimmed)) return trimmed;
  return cwd ? resolve(cwd, trimmed) : trimmed;
}

export function extractFileApprovalPaths(params, trackedPaths = [], cwd = undefined) {
  const raw = [];
  if (Array.isArray(trackedPaths)) raw.push(...trackedPaths);
  if (Array.isArray(params?.changes)) raw.push(...extractItemChangePaths(params.changes));
  if (params?.fileChanges && typeof params.fileChanges === 'object' && !Array.isArray(params.fileChanges)) {
    for (const [key, change] of Object.entries(params.fileChanges)) {
      if (key) raw.push(key);
      if (typeof change?.move_path === 'string' && change.move_path.trim()) raw.push(change.move_path.trim());
      if (typeof change?.movePath === 'string' && change.movePath.trim()) raw.push(change.movePath.trim());
      if (typeof change?.unified_diff === 'string') raw.push(...extractPatchPaths(change.unified_diff));
    }
  }
  for (const field of [params?.path, params?.filePath, params?.grantRoot]) {
    if (typeof field === 'string' && field.trim()) raw.push(field.trim());
  }
  for (const patchField of [params?.patch, params?.diff, params?.input]) {
    if (typeof patchField === 'string') raw.push(...extractPatchPaths(patchField));
  }
  const seen = new Set();
  const result = [];
  for (const item of raw) {
    const normalized = normalizeCandidatePath(item, cwd);
    if (!normalized) continue;
    const key = normalized.toLowerCase();
    if (seen.has(key)) continue;
    seen.add(key);
    result.push(normalized);
  }
  return result;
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

// Wrap the private app-server transport, including resumed threads. The bootstrap
// connection never starts a turn. Only discovery and a reload can be retried.
export async function openCodexTransport({ hubSession, signal, ...connection }, dial = connect) {
  const rpc = await dial(connection);
  if (!hubSession) return rpc;
  return {
    close: () => rpc.close(),
    async call(method, params) {
      if (method === 'turn/start') {
        await ensureHubReady(rpc, params.threadId, hubSession, signal);
        signal.throwIfAborted();
      }
      return rpc.call(method, params);
    },
  };
}

export async function ensureHubReady(rpc, threadId, session, signal, { timeoutMs = 6000, wait = delay } = {}) {
  const expected = hubToolNames(session);
  const failure = () => new Error('cli.hub_unavailable');
  const stop = new AbortController();
  const deadline = AbortSignal.any([signal, stop.signal]);
  const timer = setTimeout(() => stop.abort(failure()), timeoutMs);
  const interrupted = new Promise((_, reject) => {
    deadline.addEventListener('abort', () => reject(deadline.reason), { once: true });
  });
  try {
    for (let attempt = 0; attempt < 4; attempt++) {
      deadline.throwIfAborted();
      try {
        if (attempt === 1) await Promise.race([rpc.call('config/mcpServer/reload', null), interrupted]);
        if (attempt > 0) await wait(100 * attempt, undefined, { signal: deadline });
        deadline.throwIfAborted();
        const result = await Promise.race([rpc.call('mcpServerStatus/list',
          { threadId, serverName: 'puddinghub', detail: 'toolsAndAuthOnly' }), interrupted]);
        const hub = result.data.find(server => server.name === 'puddinghub');
        if (hub?.tools && !hub.toolsError && expected.every(name => Object.hasOwn(hub.tools, name))) return;
      } catch {
        deadline.throwIfAborted();
        if (rpc.closed) break;
      }
    }
    throw failure();
  } finally { clearTimeout(timer); }
}

// The transport is private to this operation. Only the final public assistant item crosses it.
export async function codexTurn({
  executable, cwd, tools, requestTool, signal, session, hubPipe, images = [],
  permissionMode = 'auto', peerReply = false, peerReadOnly = false, peerNativeTools = false, onText, progress,
}, text, open = openCodexTransport) {
  const taskAssignment = session?.taskAssignment === true;
  const policy = codexPolicy({ permissionMode, peerReply, peerReadOnly, peerNativeTools, taskAssignment });
  const activity = progress && codexActivity(progress);
  let threadId, finalText, modelId;
  let prompting = false, answerId, turnId;
  let sample, completedTurn, firstTextMs = null;
  const fileChangesByItemId = new Map();
  const start = performance.now();
  const end = Promise.withResolvers();
  end.promise.catch(() => {});
  const fail = code => end.reject(new Error(code));
  const connection = { executable, cwd,
    ...(session && { args: ['-c', 'sqlite_home=' + JSON.stringify(session.stateDirectory), 'app-server', '--listen', 'stdio://'] }) };
  const rpc = await open({
    ...connection, signal, hubSession: hubPipe ? (session ?? {}) : null, onClose: () => fail('cli.interrupted'),
    onEvent(method, params) {
      if (!prompting || !threadId || params.threadId !== threadId) return;
      if (method === 'turn/started') turnId = params.turn?.id;
      if (turnId && (params.turnId ?? params.turn?.id ?? turnId) !== turnId) return;
      if (method === 'item/started' && params.item?.type === 'fileChange' && typeof params.item.id === 'string')
        fileChangesByItemId.set(params.item.id, extractItemChangePaths(params.item.changes));
      if (method === 'item/fileChange/patchUpdated' && typeof params.itemId === 'string')
        fileChangesByItemId.set(params.itemId, extractItemChangePaths(params.changes));
      if (method === 'item/completed' && params.item?.type === 'fileChange' && typeof params.item.id === 'string')
        fileChangesByItemId.delete(params.item.id);
      activity?.(method, params);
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
        else {
          const error = params.turn.error;
          const status = error?.httpStatusCode ?? error?.codexErrorInfo?.httpConnectionFailed?.httpStatusCode;
          if (status === 429 || error?.codexErrorInfo === 'usageLimitExceeded') fail('cli.rate_limited');
          else if (status === 402 || error?.code === 'insufficient_quota') fail('cli.insufficient_balance');
          else fail(/unauthorized|not.logged.in|401|authentication required/i.test(error?.message ?? '')
            ? 'cli.auth_required' : 'cli.turn_failed');
        }
      }
    },
    async onRequest(method, params) {
      if (method === 'item/tool/call') {
        if (!threadId || params.threadId !== threadId || !tools.includes(params.tool) || params.namespace)
          throw new Error('cli.tool_denied');
        const result = await requestTool(params.callId, params.tool, params.arguments);
        return { success: result.allowed, contentItems: [{ type: 'inputText', text: result.message }] };
      }
      if (typeof method === 'string' && /approval/i.test(method) && requestTool) {
        const requestThreadId = params?.threadId ?? params?.conversationId;
        if (!threadId || (requestThreadId && requestThreadId !== threadId) ||
            (!taskAssignment && peerReply && !peerNativeTools)) return { decision: 'decline' };
        const isFile = /file|patch/i.test(method);
        const allowed = result => result.allowed && (!taskAssignment ||
          (!policy.disableShell && (!isFile || policy.sandbox === 'workspace-write')));
        const baseCallId = String(params?.approvalId ?? params?.callId ?? params?.itemId ??
          ('codex-approval-' + Date.now() + '-' + Math.random().toString(36).slice(2, 8)));
        if (isFile) {
          // A grantRoot is a directory-wide approval, not a file target.
          const targetPaths = taskAssignment && params?.grantRoot != null ? [] :
            extractFileApprovalPaths(params, fileChangesByItemId.get(params?.itemId), cwd);
          if (targetPaths.length === 0) {
            const result = await requestTool(baseCallId, 'studio_native_tool', { category: 'write', toolName: method });
            return !taskAssignment && allowed(result) ? { decision: 'accept' } : { decision: 'decline' };
          }
          for (let i = 0; i < targetPaths.length; i++) {
            const callId = i === 0 ? baseCallId : `${baseCallId}#${i}`;
            const result = await requestTool(callId, 'studio_native_tool', {
              category: 'write', toolName: method, path: targetPaths[i],
            });
            if (!allowed(result)) return { decision: 'decline' };
          }
          return { decision: 'accept' };
        }
        // commandActions are summaries. Never substitute them for the actual command on assignments.
        const command = taskAssignment ? assignmentCommand(params?.command)
          : Array.isArray(params?.command) ? params.command.join(' ')
          : typeof params?.command === 'string' ? params.command
          : typeof params?.parsedCmd === 'string' ? params.parsedCmd
          : Array.isArray(params?.commandActions)
            ? params.commandActions.map(a => a?.command).filter(Boolean).join(' && ') || undefined
            : undefined;
        const result = await requestTool(baseCallId, 'studio_native_tool', {
          category: 'shell', toolName: method, ...(command ? { command } : {}),
          ...(taskAssignment && { path: params?.cwd ?? cwd }),
        });
        return allowed(result) ? { decision: 'accept' } : { decision: 'decline' };
      }
      throw new Error('cli.tool_denied');
    },
  }).catch(() => { throw new Error('cli.unavailable'); });
  const abort = () => rpc.close();
  signal.addEventListener('abort', abort, { once: true });
  try {
    signal.throwIfAborted();
    const { limited, sandbox, approvalPolicy, disableShell } = policy;
    const hubServers = hubPipe ? { puddinghub: hubMount(hubPipe, session) } : {};
    const options = {
      cwd, sandbox, approvalPolicy, ...(session?.model && { model: session.model }),
      config: {
        ...(taskAssignment ? { 'features.shell_tool': !disableShell, 'features.unified_exec': false }
          : disableShell ? { 'features.shell_tool': false } : {}),
        ...(limited ? { 'features.apps': false, 'features.plugins': false, mcp_servers: hubServers }
          : hubPipe ? { mcp_servers: hubServers } : {}),
      },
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
    const input = [{ type: 'text', text: images.length && !text?.trim() ? '请查看所附图片。' : text },
      ...images.map(img => ({ type: 'localImage', path: img.path }))];
    const effort = session?.parameters?.reasoningEffort;
    await rpc.call('turn/start', { threadId, input, ...(effort && { effort }) });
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
