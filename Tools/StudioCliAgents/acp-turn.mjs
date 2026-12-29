import { spawn } from 'node:child_process';
import { createHash } from 'node:crypto';
import { open as openFile } from 'node:fs/promises';
import { createInterface } from 'node:readline';
import { setTimeout as delay } from 'node:timers/promises';
import { acpHubTools, hubMount, watchHubList } from './pudding-hub.mjs';

// Provider errors can contain prompts, authorization headers and local paths. Only these
// classifications, the ACP operation and numeric RPC code may leave the worker.
function category(value) {
  if (/user location is not supported/i.test(value)) return 'region_unsupported';
  if (/session not found|unknown session/i.test(value)) return 'session_not_found';
  if (/method not found|not implemented|load session is not supported/i.test(value)) return 'method_unavailable';
  if (/authentication required|not signed in|unauthenticated/i.test(value)) return 'auth_required';
  if (/permission denied|access (?:is )?denied|EACCES|EPERM/i.test(value)) return 'access_denied';
  if (/unexpected EOF|ECONNRESET|connection reset|network unavailable/i.test(value)) return 'network';
  if (/^unknown model ID\b/i.test(value)) return 'unknown_model';
  if (/model catalog|failed to construct executor|model unavailable/i.test(value)) return 'model_unavailable';
  return undefined;
}

function acpError(reason, phase, stderr, rpc, stopReason) {
  const error = new Error(reason);
  const provider = /\b(FAILED_PRECONDITION|PERMISSION_DENIED|UNAUTHENTICATED|RESOURCE_EXHAUSTED|UNAVAILABLE|INTERNAL) \(code (\d{3})\):/.exec(rpc?.message ?? '');
  error.diagnostic = { phase, rpcCode: Number.isInteger(rpc?.code) ? rpc.code : undefined,
    cause: category(rpc?.message ?? ''), stderr: category(stderr), stopReason,
    providerStatus: provider?.[1], providerCode: provider ? Number(provider[2]) : undefined };
  return error;
}

// Do not infer an operation from the display title. Match one literal path, no
// shell expressions, pipes, wildcards, recursion, or additional commands.
function directoryRequest(tool) {
  if (tool.name === 'list_dir' && Object.keys(tool.rawInput ?? {}).length === 1)
    return tool.rawInput?.DirectoryPath;
  const command = tool.rawInput?.CommandLine;
  if (tool.name !== 'run_command' || tool.kind !== 'execute' || typeof command !== 'string' ||
      command.length > 1024 || /[\r\n]/.test(command)) return;
  const match = /^Get-ChildItem +(?:-(?:LiteralPath|Path) +)?(?:"([^"]+)"|'([^']+)'|(\S+))(?: +-Name)? *$/i.exec(command);
  return match?.[1] ?? match?.[2] ?? match?.[3];
}

// Native reads may include provider options and omit a bound with null.
// Scoped reads authorize only one Path and explicitly validated bounds.
function validReadRange(args, { native = false } = {}) {
  if (!native && Object.keys(args).some(k => !['Path', 'StartLine', 'EndLine'].includes(k))) return false;
  function line(key, fallback) {
    if (!Object.hasOwn(args, key) || (native && args[key] == null)) return fallback;
    let n = args[key];
    if (typeof n === 'string' && /^[1-9][0-9]{0,9}$/.test(n)) n = Number(n);
    return Number.isSafeInteger(n) && n > 0 && n <= 2147483647 ? n : NaN;
  }
  return line('StartLine', 1) <= line('EndLine', 2147483647);
}

function blockedOperation(reason) {
  if (typeof reason === 'string' && reason.length > 0 && !reason.startsWith('cli.')) return reason;
  switch (reason) {
    case 'cli.read_scope': return '要读取的文件不在当前项目的可读范围内。请确认文件位置，或提供需要分析的片段。';
    case 'cli.read_timeout':
    case 'cli.approval_timeout': return '本次审批暂时没有结果，操作未执行。可以稍后重试。';
    case 'cli.read_denied': return '这次文件读取未获允许。可以提供需要分析的非敏感片段。';
    case 'cli.approval_denied': return '这次查看目录未获允许。可以提供需要分析的目录清单。';
    case 'cli.read_invalid': return '本次读取请求的路径或行号不受支持。请指定单个项目文件，行号从 1 开始。';
    default: return '本次工具操作未获允许。可以缩小任务范围，或让我根据已有信息继续。';
  }
}

function classifyAcpNativeTool(name, tool) {
  const lower = String(name ?? '').toLowerCase();
  const kind = String(tool?.kind ?? '').toLowerCase();
  const raw = tool?.rawInput && typeof tool.rawInput === 'object' ? tool.rawInput : {};
  const targets = [raw.Path, raw.path, raw.TargetFile, raw.filePath]
    .filter(value => typeof value === 'string' && value.trim() && !value.includes('\0'));
  // A directory or incidental command is not a file target. Send ambiguous
  // writes without a path so Core can deny and audit them as such.
  if (lower === 'write_file' || lower === 'edit_file')
    return { category: 'write', path: new Set(targets).size === 1 ? targets[0] : undefined };
  const path = targets[0] ?? (typeof raw.DirectoryPath === 'string' ? raw.DirectoryPath : undefined);
  const command = typeof raw.CommandLine === 'string' ? raw.CommandLine
    : typeof raw.command === 'string' ? raw.command : undefined;
  if (kind === 'execute' || lower.includes('command') || lower.includes('shell') || lower.includes('bash') || lower.includes('terminal') || command)
    return { category: 'shell', path, command };
  if (kind === 'edit' || kind === 'delete' || lower.includes('write') || lower.includes('edit') || lower.includes('patch') || lower.includes('replace') || lower.includes('delete') || lower.includes('create'))
    return { category: 'write', path, command };
  if (kind === 'fetch' || lower.includes('web') || lower.includes('http') || lower.includes('fetch') || lower.includes('search_web'))
    return { category: 'network', path, command };
  if (lower === 'list_dir' || lower.includes('list'))
    return { category: 'list', path, command };
  if (kind === 'read' || lower.includes('read') || lower.includes('view') || lower.includes('grep') || lower.includes('find') || lower.includes('search'))
    return { category: 'read', path, command };
  return { category: 'other', path, command };
}

// agy may put the proxy arguments on tool_call, request_permission, or both.
// Keep only the qualified name. An explicit invalid target must never fall back
// to an earlier valid one, even when both frames have the same toolCallId.
function assignmentProxyTarget(raw, previous) {
  if (raw === undefined) return previous;
  if (raw?.ServerName !== 'puddinghub' || typeof raw.ToolName !== 'string') return null;
  const target = 'puddinghub/' + raw.ToolName;
  return previous === undefined || previous === target ? target : null;
}

function assignmentReview(name, tool) {
  const raw = tool.rawInput;
  const unknown = { category: 'other' };
  if (!raw || typeof raw !== 'object' || Array.isArray(raw)) return unknown;
  const targets = [raw.Path, raw.path, raw.DirectoryPath, raw.TargetFile, raw.filePath, raw.AbsolutePath,
    raw.SourceFile, raw.DestinationPath, raw.SearchPath].filter(v => v != null);
  const path = targets[0];
  if (new Set(targets).size > 1 || (path != null && typeof path !== 'string')) return unknown;
  if (name === 'run_command' && (tool.kind == null || tool.kind === 'execute') && !targets.length) {
    const dirs = [raw.Cwd, raw.cwd, raw.WorkingDirectory].filter(v => v != null);
    if (new Set(dirs).size > 1 || (dirs.length && typeof dirs[0] !== 'string') || raw.command != null) return unknown;
    return { category: 'shell', path: dirs[0] ?? process.cwd(), command: raw.CommandLine };
  }
  if (raw.CommandLine != null || raw.command != null) return unknown;
  if (name === 'read_file' && (tool.kind == null || tool.kind === 'read') && validReadRange(raw, { native: true }))
    return { category: 'read', path: raw.Path };
  if (name === 'list_dir' && (tool.kind == null || ['read', 'search'].includes(tool.kind)))
    return { category: 'list', path: raw.DirectoryPath };
  if (['write_file', 'edit_file', 'write_to_file', 'replace_file_content', 'multi_replace_file_content'].includes(name) &&
      raw.DirectoryPath == null && raw.DestinationPath == null && raw.SourceFile == null && raw.SearchPath == null &&
      (tool.kind == null || tool.kind === 'edit'))
    return { category: 'write', path };
  return unknown;
}

function permission(params, kind) {
  const option = params?.options?.find(o => o.kind === kind && typeof o.optionId === 'string' && o.optionId);
  return option ? { outcome: 'selected', optionId: option.optionId } : { outcome: 'cancelled' };
}

import { resultText, toolExitCode } from './cli-progress.mjs';

// agy may mark a tool completed even when the child command failed. Read the
// envelope before resultText keeps only the last 512 characters of the output.
function commandHeaderCode(value) {
  const first = Array.isArray(value) ? value[0] : value;
  const text = typeof first === 'string' ? first :
    first?.content?.text ?? first?.text ?? first?.output ?? first?.stdout;
  if (typeof text !== 'string') return;
  const match = /^\s*(?:Duration: [^\r\n]{1,64}\r?\n)?Command exited with code (-?\d+)\.(?:\r?\n|$)/.exec(text);
  return match?.[1];
}

function acpExitCode(u, name) {
  const raw = u.rawOutput;
  return raw?.exitCode ?? raw?.exit_code ?? u.exitCode ?? u.exit_code ??
    (name === 'run_command' ? commandHeaderCode(raw) ?? commandHeaderCode(u.content) : undefined);
}

function reportUpdate(progress, u, name, exitCode) {
  if (u.sessionUpdate === 'agent_thought_chunk' && u.content?.type === 'text') {
    progress.note('thinking',u.content.text);
    return;
  }
  if (u.sessionUpdate !== 'tool_call' && u.sessionUpdate !== 'tool_call_update') return;
  const id = u.toolCallId;
  const info = classifyAcpNativeTool(name,u);
  const category = name?.startsWith?.('mcp') ? 'mcp' : info.category === 'list' ? 'read' : info.category;
  const input = info.command || info.path ? {command:info.command,path:info.path} :
    u.rawInput ?? {path:u.locations?.[0]?.path,title:u.title};
  progress.start(id, name || u.title || u.kind, category, input);
  const output = resultText(u.rawOutput) || resultText(u.content);
  if (exitCode !== undefined) {
    progress.end(id,exitCode,output,u.durationMs);
  } else progress.output(id,output);
}

// Only discovery before the first prompt may restart the private ACP process.
// Keep the same native binding, permission snapshot and overall timeout.
class HubDiscoveryError extends Error {
  constructor(phase, cause) {
    super('cli.hub_unavailable');
    this.diagnostic = { phase, cause };
  }
}

export async function acpTurn(req, text, signal, open = spawn, wait = delay) {
  signal.throwIfAborted();
  if (!req.hubPipe && (req.session.manageTasks === true || req.session.taskDiscussion === true))
    throw new HubDiscoveryError('initialize', 'hub_endpoint_missing');
  const start = performance.now();
  try {
    return await acpAttempt(req, text, signal, open, wait, start);
  } catch (error) {
    if (!(error instanceof HubDiscoveryError) || signal.aborted || performance.now() - start >= req.timeoutMs) throw error;
    const reason = error.diagnostic.cause === 'hub_list_mismatch' ? '协作工具与本轮授权不符' :
      error.diagnostic.cause === 'hub_list_missing' ? '未收到协作工具清单' : '无法核对协作工具清单';
    req.progress?.note('progress', reason + '，正在重新连接，消息尚未发送。\n');
    return acpAttempt(req, text, signal, open, wait, start);
  }
}

// The file can change during the ACP handshake. Verify the exact bytes we encode
// and finish validating every attachment before sending the prompt.
async function readPromptImage(img, remaining, signal) {
  const file = await openFile(img.path, 'r');
  try {
    const stat = await file.stat();
    if (!stat.isFile() || !stat.size || stat.size > Math.min(remaining, 10 * 1024 * 1024))
      throw new Error('cli.images_invalid');
    const bytes = await file.readFile({ signal });
    if (bytes.length !== stat.size || createHash('sha256').update(bytes).digest('hex') !== img.sha256?.toLowerCase())
      throw new Error('cli.images_invalid');
    return bytes;
  } finally {
    await file.close();
  }
}

// session/load plays back history through the same update channel: start collecting
// public text only after load completes and our prompt is submitted.
async function acpAttempt(req, text, signal, open, wait, start) {
  signal.throwIfAborted();
  const pending = new Map();
  const assignment = req.session.taskAssignment === true;
  const nativeTools = assignment ? req.peerReply && req.peerNativeTools === true && req.permissionMode === 'task-worktree'
    : req.peerReply ? req.peerNativeTools === true : req.userChat === true;
  const acpArgs = ['acp', '--stdio', ...(nativeTools ? [] : ['--sandbox']), '--gemini-dir', req.session.stateDirectory,
    '--app-data-dir', 'session-state'];
  const child = open(req.executable, acpArgs, { cwd: process.cwd(), windowsHide: true, stdio: ['pipe', 'pipe', 'pipe'] });
  let stderr = '', phase = 'initialize';
  child.stderr.setEncoding('utf8').on('data', chunk => { stderr = (stderr + chunk).slice(-4096); });
  const activeTools = new Map();
  const pendingExits = new Map();
  const allowedHubTools = acpHubTools(req.session);
  let denied, failedTool = false, textOnly = false;
  let streamText;
  const lines = createInterface({ input: child.stdout });
  let next = 0, handle, context, collecting = false, reply = '', bytes = 0, firstTextMs = null, failure;
  const send = message => child.stdin.write(JSON.stringify({ jsonrpc: '2.0', ...message }) + '\n');
  const lifetime = new AbortController();
  function stop(reason) {
    failure ??= acpError(reason, phase, stderr);
    lifetime.abort(failure);
    for (const waiter of pending.values()) waiter.reject(failure);
    pending.clear();
    child.kill();
  }
  const abort = () => stop('cli.interrupted');
  const timer = setTimeout(() => stop('cli.timeout'), req.timeoutMs - (performance.now() - start));
  signal.addEventListener('abort', abort, { once: true });
  child.on('error', () => stop('cli.launch_failed'));
  child.on('close', () => stop('cli.interrupted'));
  child.stdin.on('error', () => stop('cli.interrupted'));
  function call(method, params) {
    if (failure) throw failure;
    const id = ++next;
    const waiter = Promise.withResolvers();
    phase = method;
    pending.set(id, { ...waiter, method });
    send({ method, params, id });
    return waiter.promise;
  }
  function identify(tool) {
    const active = activeTools.get(tool.toolCallId);
    const name = tool.name ?? active?.name;
    if (!assignment || (name !== 'call_mcp_tool' && active?.name !== 'call_mcp_tool')) return { name };
    if (active && active.name !== name) return { name: 'call_mcp_tool', target: null };
    return { name, target: assignmentProxyTarget(tool.rawInput, active?.target) };
  }
  async function decide(params) {
    const reject = permission(params, 'reject_once');
    const tool = params?.toolCall;
    if (textOnly || !collecting || failure || params?.sessionId !== handle || !tool?.toolCallId) return reject;
    const { name, target } = identify(tool);
    const allow = permission(params, 'allow_once');
    const proxy = assignment && name === 'call_mcp_tool';
    if (req.hubPipe && allowedHubTools.has(proxy ? target : name)) return allow;
    if (assignment) {
      // All non-Hub permission requests (also T0, malformed and unknown tools)
      // go to Core for one-shot review. Never infer authority from a title or kind.
      const review = assignmentReview(name, tool);
      if (!req.requestTool || allow.outcome !== 'selected') return reject;
      const decision = await req.requestTool(tool.toolCallId, 'studio_native_tool',
        { toolName: String(name ?? 'tool'), ...review });
      if (!proxy && decision.allowed === true && (nativeTools || (req.peerReadOnly &&
          req.permissionMode === 'task-readonly' && ['read', 'list', 'shell'].includes(review.category)))) return allow;
      denied = decision.message || 'cli.tool_denied';
      return reject;
    }
    if (req.peerReply && !req.peerReadOnly && !nativeTools) {
      denied = 'cli.tool_denied';
      return reject;
    }
    // Even in full mode Core owns delegation guardrails, emergency stop and audit.
    if (nativeTools) {
      if (!req.requestTool || allow.outcome !== 'selected') {
        denied = 'cli.tool_denied';
        return reject;
      }
      const args = tool.rawInput;
      if (name === 'read_file' && ((tool.kind != null && tool.kind !== 'read') ||
          typeof args?.Path !== 'string' || !args.Path.trim() || args.Path.includes('\0') ||
          !validReadRange(args, { native: true }))) {
        denied = 'cli.read_invalid';
        return reject;
      }
      const info = classifyAcpNativeTool(name, tool);
      const decision = await req.requestTool(tool.toolCallId, 'studio_native_tool', {
        category: info.category,
        toolName: String(name ?? 'tool'),
        ...(info.path ? { path: info.path } : {}),
        ...(info.command ? { command: info.command } : {}),
      });
      if (decision.allowed === true) return allow;
      denied = decision.message || 'cli.tool_denied';
      return reject;
    }
    // Keep scoped, read-only grants independent of native access.
    // Native reads have one structured Path. Never turn a shell command,
    // a title, or a replayed session update into permission to read a file.
    if (name === 'read_file') {
      const args = tool.rawInput;
      if ((!req.hubPipe && !req.peerReadOnly) || !req.requestTool || allow.outcome !== 'selected' ||
          (tool.kind != null && tool.kind !== 'read') ||
          !args || !validReadRange(args) || typeof args.Path !== 'string' ||
          args.Path.length > 512 || !/^[A-Za-z]:[\\/][\p{L}\p{N}_ .\\/-]+$/u.test(args.Path) ||
          args.Path.split(/[\\/]/).slice(1).some(p => !p || p.startsWith('.') || /[. ]$/.test(p))) {
        denied = req.userChat ? 'cli.read_invalid' : 'cli.read_denied';
        return reject;
      }
      const decision = await req.requestTool(tool.toolCallId, 'studio_read_file', { path: args.Path });
      if (decision.allowed === true) return allow;
      denied = ['cli.read_timeout', 'cli.read_scope'].includes(decision.message) ? decision.message : 'cli.read_denied';
      return reject;
    }
    const path = directoryRequest(tool);
    if (req.requestTool && allow.outcome === 'selected' && typeof path === 'string' &&
        /^[A-Za-z]:[\\/][\p{L}\p{N}_ .\\/-]*$/u.test(path) && !path.split(/[\\/]/).includes('..')) {
      const decision = await req.requestTool(tool.toolCallId, 'studio_list_directory', { path });
      if (decision.allowed === true) return allow;
      denied = decision.message === 'cli.approval_timeout' ? 'cli.approval_timeout' :
        decision.message === 'cli.approval_denied' ? 'cli.approval_denied' : 'cli.tool_denied';
    } else denied = 'cli.tool_denied';
    return reject;
  }
  lines.on('line', line => {
    if (line.length > 2_000_000) return stop('cli.output_limit');
    let frame;
    try { frame = JSON.parse(line); } catch { return stop('cli.invalid_reply'); }
    if (frame.method && frame.id != null) {
      if (frame.method === 'session/request_permission')
        decide(frame.params).then(outcome => {
          if (!failure && !child.stdin.writableEnded) send({ id: frame.id, result: { outcome } });
        }).catch(() => stop('cli.interrupted'));
      else send({ id: frame.id, error: { code: -32601, message: 'Unavailable' } });
    } else if (frame.method === 'session/update' && collecting && !failure && frame.params?.sessionId === handle) {
      const u = frame.params.update;
      let name;
      let exitCode;
      if (u?.sessionUpdate === 'usage_update' && Number.isSafeInteger(u.used) && u.used >= 0 &&
          Number.isSafeInteger(u.size) && u.size > 0) context = { contextUsedTokens: u.used, contextWindowTokens: u.size, contextSource: 'cli' };
      if (u?.sessionUpdate === 'tool_call' || u?.sessionUpdate === 'tool_call_update') {
        const id = u.toolCallId;
        const identity = identify(u);
        name = identity.name;
        const code = acpExitCode(u, name);
        if (['completed','failed','cancelled','canceled'].includes(u.status)) {
          exitCode = toolExitCode(code ?? pendingExits.get(id), u.status !== 'completed');
          if (exitCode !== 0) failedTool = true;
          pendingExits.delete(id);
          activeTools.delete(id);
        } else if (typeof id === 'string') {
          if (typeof name === 'string') activeTools.set(id, identity);
          if (code !== undefined) pendingExits.set(id, code);
        }
      }
      if (u && req.progress) reportUpdate(req.progress,u,name,exitCode);
      if (u?.sessionUpdate === 'agent_message_chunk' && u.content?.type === 'text' &&
          typeof u.content.text === 'string' && u.content.text) {
        bytes += Buffer.byteLength(u.content.text);
        if (bytes > 64_000) return stop('cli.output_limit');
        firstTextMs ??= Math.round(performance.now() - start);
        reply += u.content.text;
        // agy embeds provider errors (possibly split across frames) in warning
        // text. Hold warning-prefixed answers until the final usage check.
        if (streamText === undefined && u.content.text.trimStart())
          streamText = !u.content.text.trimStart().startsWith('⚠');
        if (streamText) req.onText?.(u.content.text);
      }
    } else if (pending.has(frame.id)) {
      const waiter = pending.get(frame.id);
      pending.delete(frame.id);
      if (waiter.method === 'session/prompt') collecting = false;
      if (frame.error) {
        const rpc = frame.error;
        const cause = category(rpc.message ?? '');
        const canReopen = waiter.method === 'session/load' && (rpc.code === -32601 ||
          cause === 'session_not_found' || cause === 'method_unavailable');
        waiter.reject(acpError(canReopen ? 'cli.acp_load_unavailable' : 'cli.acp_request_failed', waiter.method, stderr, rpc));
      }
      else waiter.resolve(frame.result);
    }
  });
  try {
    const init = await call('initialize', { protocolVersion: 1, clientCapabilities: {} });
    if (init.protocolVersion !== 1) throw new Error('cli.unsupported_protocol');
    if (req.images?.length && init.agentCapabilities?.promptCapabilities?.image !== true)
      throw new Error('cli.images_unsupported');
    if (req.session.handle && init.agentCapabilities?.loadSession === false)
      throw acpError('cli.acp_load_unavailable', 'session/load', stderr);
    const check = req.hubPipe ? await watchHubList(req.hubPipe, req.session).catch(() => {
      throw new HubDiscoveryError('initialize', 'hub_check_failed');
    }) : null;
    let opened;
    try {
      const options = { cwd: process.cwd(), mcpServers: check
        ? [{ name: 'puddinghub', ...hubMount(req.hubPipe, req.session), env: check.env }] : [] };
      if (req.session.handle) {
        handle = req.session.handle;
        opened = await call('session/load', { ...options, sessionId: handle });
      } else {
        opened = await call('session/new', options);
        handle = opened.sessionId;
        if (!handle) throw new Error('cli.invalid_reply');
      }
      if (check) {
        const cause = await check.verify(lifetime.signal).catch(error => { throw failure ?? error; });
        if (failure) throw failure;
        if (cause) throw new HubDiscoveryError(phase, cause);
      }
    } finally { check?.close(); }
    const model = req.session.model ?? opened.models?.currentModelId;
    if (model && model !== opened.models?.currentModelId) {
      const hasCatalog = opened.models?.availableModels?.length > 0 ||
        opened.configOptions?.some(option => option.id === 'model' && option.options?.length > 0);
      for (let attempt = 0; ; attempt++) {
        try { await call('session/set_model', { sessionId: handle, modelId: model }); break; }
        catch (error) {
          if (failure || error.message !== 'cli.acp_request_failed') throw error;
          const { cause, rpcCode } = error.diagnostic;
          if (['region_unsupported', 'auth_required', 'access_denied'].includes(cause)) throw error;
          if (rpcCode === -32602 && cause !== 'unknown_model') throw error;
          // agy 1.6.1 caches a failed catalog fetch for ~10 s. During that window even a
          // valid ID gets -32602. Only retry selection, never the prompt or a different model.
          const unknown = rpcCode === -32602 && cause === 'unknown_model';
          const refresh = unknown && !hasCatalog;
          const waitMs = refresh ? 10_500 : 500 * (2 ** attempt);
          if (attempt === 2 || (unknown && hasCatalog) || performance.now() - start + waitMs >= req.timeoutMs) {
            error.message = refresh ? 'cli.model_catalog_unavailable' : 'cli.model_unavailable';
            throw error;
          }
          if (refresh) req.progress?.note('progress', '反重力暂时无法加载模型列表，正在重试…\n');
          try { await wait(waitMs, undefined, { signal: lifetime.signal }); }
          catch (interrupted) { throw failure ?? interrupted; }
        }
      }
    }
    // Describe the supported operation to the planner. The approval gate still
    // validates the literal path against the original, unmodified chat message.
    const promptText = !assignment && (!req.peerReply || req.peerReadOnly) && !nativeTools && req.hubPipe && req.requestTool
      ? text + '\n\n【本机工具范围】查看项目文档或源代码时，逐个用 read_file 传入单个绝对路径 Path，等待本次读取获准。' +
        '只有用户在本条消息中明确指定目录时才可申请非递归列举，用单条 Get-ChildItem -LiteralPath "用户给出的目录"。' +
        '无需本机操作时直接回答。操作未获允许时不要换用命令绕过，请用文字说明已经完成的部分和下一步。'
      : text;
    async function prompt(content, images = []) {
      const parts = content?.trim() || !images.length ? [{ type: 'text', text: content }] : [];
      let remaining = 20 * 1024 * 1024;
      for (const img of images) {
        const bytes = await readPromptImage(img, remaining, lifetime.signal)
          .catch(() => { throw failure ?? new Error('cli.images_invalid'); });
        remaining -= bytes.length;
        parts.push({ type: 'image', data: bytes.toString('base64'), mimeType: img.mimeType });
      }
      collecting = true;
      return call('session/prompt', { sessionId: handle, prompt: parts });
    }
    let result = await prompt(promptText, req.images);
    let priorUsage;
    // Some native clients stop silently on reject_once. Give the same chat one
    // text-only continuation, never repeat the original task or any tool call.
    if ((req.userChat || req.peerReply) && denied && result.stopReason === 'end_turn' && !reply.trim()) {
      const hint = !assignment && req.peerReply && !nativeTools
        ? '同伴来信未获允许使用本机工具。请根据来信给出建议，明确哪些内容尚未验证，必要时向发信方索取非敏感片段。'
        : blockedOperation(denied);
      priorUsage = result.usage ?? {};
      textOnly = true;
      result = await prompt('上一步操作未执行。' + hint +
        ' 请仅用文字回答用户，根据已有信息继续，明确已完成和受阻的部分。不要调用工具、重复操作或声称已获得结果。');
      // A synthesized answer must never wake the requester as a real peer reply.
      if (!req.peerReply && result.stopReason === 'end_turn' && !reply.trim()) {
        reply = '助手未能继续处理。' + hint;
        req.onText?.(reply);
      }
    }
    if (result.stopReason !== 'end_turn' || !reply.trim() || reply.length > 16000) {
      const stopReason = ['cancelled','refusal','max_turn_requests','max_tokens','end_turn'].includes(result.stopReason)
        ? result.stopReason : 'unknown';
      const reason = stopReason !== 'end_turn' ? 'cli.no_successful_result' : reply.length > 16000
        ? 'cli.reply_too_long' : denied ?? (failedTool ? 'cli.tool_failed' : 'cli.empty_reply');
      throw acpError(reason, phase, stderr, null, stopReason);
    }
    // agy can return transport/provider failures as a warning chunk followed by a successful ACP stop.
    if (!result.usage && /^⚠\s*(?:failed to construct executor:|[A-Z_]+ \(code \d+\):)/i.test(reply.trim())) {
      throw acpError('cli.acp_provider_failed', phase, stderr, { message: reply }, 'end_turn');
    }
    const number = v => Number.isSafeInteger(v) && v >= 0 ? v : null;
    const u = { ...result.usage };
    if (priorUsage) {
      for (const key of ['inputTokens', 'cachedReadTokens', 'cachedWriteTokens', 'outputTokens', 'totalTokens']) {
        const a = number(priorUsage[key]), b = number(u[key]);
        u[key] = a === null || b === null ? null : number(a + b);
      }
    }
    const input = number(u.inputTokens), read = number(u.cachedReadTokens), write = number(u.cachedWriteTokens);
    const output = number(u.outputTokens), total = number(u.totalTokens);
    const separate = [input, read, write, output, total].every(v => v !== null) && total === input + read + write + output;
    const modelName = opened.models?.availableModels?.find(m => m.modelId === model)?.name;
    return { handle, text: reply.trim(), modelId: model, modelName, usage: { ...context, inputTokens: separate ? input + read + write : input, outputTokens: output,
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
