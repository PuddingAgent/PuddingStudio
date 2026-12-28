// Presentation only. Never send a translated error, invented answer or display label as a decision.
const messages = new Map([
  ['completion_requires_gate', '请先完成交付验收，再确认完成。'],
  ['acceptance_not_verified', '交付尚未核实，请查看验收单。'],
  ['forbidden', '没有操作权限，请联系工作区管理员。'],
  ['unauthorized', '登录已失效，请重新登录。'],
  ['version_conflict', '内容已更新，请刷新后重试。'],
  ['approval_required', '请先确认这项操作。'],
  ['needs_user', '需要你补充信息。'],
  ['budget_exhausted', '可用额度已用完，请检查额度。'],
  ['retry_exhausted', '多次尝试仍未成功，请检查任务。'],
  ['candidate_owner_disposed', '原会话已结束'],
  ['history_changed', '历史消息已变化'],
  ['apply_patch verification failed', '修改未能与当前文件匹配，请核对内容。'],
  ['gate_attention', '自动验收遇到问题，请查看验收单。'],
  ['cli_image_input_unsupported', '当前 CLI 工具暂不支持图片输入，请移除图片后重试。'],
]);

export type RecoveryAction = 'quota' | 'login' | 'delivery' | 'refresh' | 'execution' | 'permission' | 'diagnostics' | 'cli';
type Advice = { explanation: string; action: RecoveryAction; code?: string };

const guidance = {
  quota: '模型可用额度不足，请检查余额或切换模型。',
  login: '登录已失效，请重新登录。',
  delivery: '消息未送达，系统已停止重试。请核对收件人后重新发送。',
  refresh: '任务状态已变化，本次操作未生效。请刷新后核对最新状态。',
  execution: '执行已结束，任务结果仍待核实。请检查执行记录。',
  permission: '没有操作权限，请联系工作区管理员。',
  cli: '本机工具的登录已失效，请在本机重新登录后刷新额度。',
  diagnostics: '操作未完成，暂时无法判断原因。请查看诊断记录。',
};

function adviceFor(input: string): Advice | undefined {
  const code = input.toLowerCase().replace(/^legacy_/, '');
  const result = (action: RecoveryAction, explanation = guidance[action]) => ({ action, explanation });
  switch (code) {
    case 'task.state_conflict':
    case 'task.version_conflict':
    case 'task_state_conflict':
    case 'task_version_conflict':
    case 'task.invalid_transition':
    case 'assignment.stale': return result('refresh');
    case 'version_conflict':
    case 'policy.version_conflict': return result('refresh', '内容已更新，请刷新后重试。');
    case 'task.not_found': return result('refresh', '找不到这项任务，请刷新任务列表。');
    case 'task.invalid_disposition': return result('execution', '当前处理结果不适用，请核对记录后重新选择。');
    case 'task.reason_required': return result('execution', '还没有填写处理理由，请核对记录并补充理由。');
    case 'task.result_required': return result('execution', '缺少任务结果，请核对执行记录并补交。');
    case 'task.artifact_required': return result('execution', '缺少交付文件，请核对记录并添加文件。');
    case 'task.not_reopenable': return result('refresh', '当前任务状态不允许重新打开，请刷新后核对。');
    case 'task.cannot_hard_delete': return result('execution', '任务无法直接删除，请检查关联记录后改用归档。');
    case 'assignment.not_found': return result('refresh', '未找到指派记录，请刷新并核对执行人。');
    case 'assignment.already_active': return result('execution', '任务已有人执行，请查看进度，避免重复指派。');
    case 'agent.not_found': return result('delivery', '找不到执行人，请重新选择。');
    case 'agent.unavailable': return result('delivery', '执行人暂不可用，请检查在线状态或更换执行人。');
    case 'capability.missing': return result('permission', '缺少所需能力，请联系管理员开通。');
    case 'policy.invalid': return result('permission', '当前规则无法使用，请联系管理员检查工作区设置。');
    case 'completion_requires_gate': return result('execution', '请先完成交付验收，再确认完成。');
    case 'acceptance_not_verified': return result('execution', '交付尚未核实，请查看验收单。');
    case 'execution_terminal_without_task_settlement':
    case 'task_completion_fact_missing':
      return result('execution', '执行已结束，但任务缺少完成凭据。请核对执行记录并补交结果。');
    case 'execution_terminal_mismatch':
      return result('execution', '执行结果与任务状态不一致，请核对执行记录。');
    case 'execution_run_lease_lost':
      return result('execution', '执行已中断，请核对已完成的步骤再决定是否重试。');
    case 'execution_run_cancelled':
      return result('execution', '执行已取消，任务尚未完成。请核对执行记录。');
    case 'execution_run_failed':
      return result('execution', '执行失败，任务尚未完成。请核对失败步骤后重试。');
    case 'delivery_terminal_without_execution':
      return result('delivery', '投递已结束，但任务没有启动。请核对执行人后重新指派。');
    case 'forbidden':
    case 'permission_denied':
    case 'access_denied': return result('permission');
    case 'budget_exhausted':
    case 'insufficient_balance':
    case 'balance_insufficient':
    case 'insufficient_quota':
    case 'quota_insufficient':
    case 'quota_exceeded':
    case 'quota_exhausted':
    case 'insufficient_credits': return result('quota');
    case 'unauthorized':
    case 'session_expired':
    case 'login_required':
    case 'auth_required':
    case 'auth_expired':
    case 'login_expired':
    case 'token_expired': return result('login');
    case 'dead_letter':
    case 'dead_lettered':
    case 'message.dead_letter':
    case 'message_dead_letter':
    case 'delivery_dead_letter':
    case 'continuation_dead_lettered': return result('delivery');
  }
  if (code.startsWith('execution_terminal_')) return result('execution');
  return undefined;
}

// Extract identifiers, never the response dump, request URL or arbitrary error metadata.
const internalCode = /\b(?:task|assignment|agent|capability|policy)\.[a-z][a-z\d_]*\b|\b(?:[a-z][a-z0-9]*\.)*[a-z][a-z\d]*_[a-z\d_]+\b|\b(?:forbidden|unauthorized|EPERM|EACCES)\b/gi;
function errorFields(value: unknown, depth = 0): string[] {
  if (depth > 3 || !value) return [];
  if (typeof value === 'string') {
    const text = value.trim();
    if (text.startsWith('{') || text.startsWith('[')) {
      try { return errorFields(JSON.parse(text), depth + 1); }
      catch { return []; }
    }
    return text ? [text] : [];
  }
  if (typeof value !== 'object') return [];
  const data = value as Record<string, unknown>;
  if (Array.isArray(value)) return errorFields(value[0], depth + 1);
  if (data.response) return errorFields((data.response as { data?: unknown }).data, depth + 1);
  return ['code', 'errorCode', 'causeCode', 'reasonCode', 'error', 'message', 'errorMessage', 'title', 'detail']
    .flatMap(key => errorFields(data[key], depth + 1));
}

export function recovery(value: unknown, status?: number): Advice | undefined {
  const fields = errorFields(value);
  const codes = fields.flatMap(field => field.replace(/(?:https?:\/\/|\/api\/)\S+/gi, '').match(internalCode) ?? []);
  const code = codes[0];
  // A localized reason may be more specific than a broad category (e.g. offline).
  const specific = fields.find(field => /[\u4e00-\u9fff]/.test(field) && !technical.test(field) &&
    !/^(?:请求|操作)?失败[。！]?$/.test(field));
  const text = fields.join(' ');
  const action = (key: RecoveryAction): Advice => ({ explanation: guidance[key], action: key, code });
  if (status === 401) return action('login');
  if (status === 403) return action('permission');
  if (/\b(?:agy|antigravity)\b/i.test(text) &&
      /登录|unauthenticated|unauthorized|log ?in|sign ?in|auth(?:entication)?[_ ](?:expired|required)/i.test(text))
    return action('cli');
  for (const id of codes) {
    const match = adviceFor(id);
    if (match) return {
      ...match, code,
      explanation: specific && id === 'agent.unavailable' ? specific : match.explanation,
    };
  }
  if (status === 402 || /(?:余额|额度)(?:已)?(?:不足|耗尽|用完|用尽)|insufficient (?:balance|quota|credits)|exceeded your current quota/i.test(text))
    return action('quota');
  if (/登录(?:状态|态)?(?:已)?(?:失效|过期)|未登录|需要重新登录|session (?:has )?expired|not logged in/i.test(text))
    return action('login');
  if (/死信|投递重试次数已达上限/.test(text)) return action('delivery');
  if (code && !messages.has(code.toLowerCase())) {
    return { ...action('diagnostics'), explanation: specific ?? guidance.diagnostics };
  }
  return undefined;
}

export function errorText(value: unknown, fallback?: string, status?: number): string {
  const advice = recovery(value, status);
  if (advice) return advice.explanation;
  const fields = errorFields(value);
  for (const field of fields) {
    if (/[\u4e00-\u9fff]/.test(field) && !technical.test(field)) return field;
  }
  for (const field of fields) {
    const readable = plainText(field, '');
    if (readable) return readable;
  }
  return fallback ?? '操作未完成，请刷新后重试。';
}

const technical = /\b(?:task|assignment|agent|capability|policy)\.[a-z][a-z\d_]*\b|[a-z][a-z\d]*_[a-z\d_]+|\b(?:forbidden|unauthorized|EPERM|EACCES|ERR_[A-Z]+)\b|cli\.exit|(?:gate|task):\/\/|\{\s*(?:"|})|\[\s*(?:["{\]\d\[-]|true\b|false\b|null\b)|^\s*(?:Error:|at \w+\.)/i;

export function plainText(value: unknown, fallback = '操作未完成，请刷新后重试。'): string {
  if (typeof value !== 'string' || !value.trim()) return fallback;
  const text = value.trim();
  const known = messages.get(text.toLowerCase());
  if (known) return known;
  if (!technical.test(text)) return text;
  const advice = recovery(text);
  if (advice && advice.action !== 'diagnostics') return advice.explanation;
  if (text.startsWith('{')) {
    try {
      const data = JSON.parse(text);
      const reason = data?.message ?? data?.title ?? data?.code;
      if (typeof reason === 'string' && !reason.trim().startsWith('{')) return plainText(reason, fallback);
    } catch { /* Partial response. */ }
  }
  return fallback;
}

export function taskIssue(task: {
  status: string;
  blockerKind?: string; blockerReason?: string;
  failureCode?: string; failureReason?: string;
}) {
  return task.status === 'Failed'
    ? { code: task.failureCode, message: task.failureReason }
    : { code: task.blockerKind, message: task.blockerReason };
}

type Prompt = {
  kind: 'start' | 'handoff' | 'reply' | 'decision' | 'tool' | 'accept' | 'approval' | 'gap' | 'stage';
  reason: string;
  requestId?: string;
  runId?: string;
  nodeId?: string;
  attempt?: number;
  sinceUtc: string;
  canRetry?: boolean;
  sessionId?: string;
};

type Action = 'approve' | 'reject' | 'reply' | 'retry' | 'accept' | 'allow_once' | 'deny' | 'open' | 'wait';
export type Choice = { label: string; consequence: string; action: Action; answer?: string };

function answers(reason: string): { question: string; choices: Choice[] } | undefined {
  // Only explicit alternatives may answer a product question. Never guess a yes/no for free text.
  let question = '';
  let options: { label: string; consequence: string }[];
  if (reason.trim().startsWith('{')) {
    try {
      const data = JSON.parse(reason);
      if (!Array.isArray(data.options)) return;
      question = plainText(data.question, '');
      options = data.options.map((o: { label?: string; consequence?: string }) => ({
        label: plainText(o?.label, ''), consequence: plainText(o?.consequence, ''),
      }));
    } catch { return; }
  } else {
    const parts = reason.split(/(?:^|[\n/／；。？]\s*)(?:选项\s*)?[ABC](?:\s*[（(]?推荐[）)]?)?\s*[：:、.]\s*/);
    question = plainText(parts.shift(), '');
    options = parts.map(text => {
      const [label, ...more] = text.split(/，|——| → /);
      return { label: plainText(label, ''), consequence: plainText(more.join('，'), '按这个方案继续办理') };
    });
  }
  if (!question || options.length < 2 || options.length > 3 ||
      options.some(o => !o.label || !o.consequence) || new Set(options.map(o => o.label)).size !== options.length) return;
  return { question, choices: options.map(o => ({ ...o, action: 'reply', answer: o.label })) };
}

export function confirmation(req: Prompt): { question: string; choices: Choice[] } {
  const question = req.kind === 'approval' && req.requestId ? '测试和独立验收都已通过，是否批准交付？'
    : plainText(req.reason, '请打开单据核对详情。').replace(/机检/g, '自动检查').replace(/节点/g, '步骤');
  const open: Choice = { action: 'open', label: '查看详情', consequence: '核对后再决定，暂不执行' };
  const wait: Choice = { action: 'wait', label: '稍后决定', consequence: '保留提醒，不改变当前进度' };
  const pair = (...choices: Choice[]) => ({ question, choices });
  if (req.kind === 'stage') return pair({ ...open, label: '审阅本次交付' }, wait);
  if (req.kind === 'tool' && req.sessionId && req.requestId && !technical.test(req.reason) && req.reason.trim())
    return pair({ action: 'deny', label: '不允许', consequence: '阻止这一次操作' },
      { action: 'allow_once', label: '仅允许这一次', consequence: '执行本次操作，下次仍需询问' });
  if (req.kind === 'accept' && req.requestId)
    return pair({ action: 'accept', label: '签收本版', consequence: '复核通过后标记为已完成' }, open);
  if (req.kind === 'approval' && req.requestId)
    return pair({ action: 'approve', label: '批准交付', consequence: '复核通过后完成任务，后续工作可开始' },
      { action: 'reject', label: '退回修改', consequence: '本版不予通过，等待重新提交' }, open);
  if (req.runId && req.nodeId && Number.isInteger(req.attempt) && Number.isFinite(Date.parse(req.sinceUtc))) {
    if (req.kind === 'reply') {
      const prompt = answers(req.reason);
      if (prompt) return prompt;
      return pair({ action: 'reply', label: '回复并继续', consequence: '用上方填写的信息继续办理' }, open);
    }
    if (req.kind === 'start' || req.kind === 'handoff') {
      const start = req.kind === 'start';
      return pair({ action: 'approve', label: start ? '同意开始' : '同意交接',
        consequence: start ? '按当前计划开始这一步' : '把当前成果交给下一步' },
        { action: 'reject', label: '退回调整', consequence: '按退回安排处理，未指定时重新做这一步' }, open);
    }
    if (req.kind === 'decision' && req.canRetry)
      return pair({ action: 'retry', label: '再试一次', consequence: '从失败的这一步重新开始' }, open);
  }
  return pair(open, wait);
}

export function versionProof(taskId: string, version: number, req: Prompt) {
  return { taskId, expectedVersion: version, kind: req.kind, expectedAttempt: req.attempt,
    expectedUpdatedAt: Date.parse(req.sinceUtc) };
}

// Count only hunk bodies. A line of code can itself start with "++" or "--".
export function changeStats(diff: string) {
  let added = 0, removed = 0, inHunk = false;
  for (const line of diff.split('\n')) {
    if (line.startsWith('diff --git ')) inHunk = false;
    if (line.startsWith('@@ ')) inHunk = true;
    if (inHunk && line.startsWith('+')) added++;
    if (inHunk && line.startsWith('-')) removed++;
  }
  return { added, removed };
}

export function passedTests(reports: { baseline: { passed: number } }[]) {
  if (!reports.length || reports.some(r => !Number.isSafeInteger(r.baseline?.passed) || r.baseline.passed < 0))
    return undefined;
  return reports.reduce((total, r) => total + r.baseline.passed, 0);
}

// Keep the wire value exclusively in API payloads and form values.
const names = new Map([
  // 文件与代码
  ['file_read', '读取文件'], ['read_file', '读取文件'],
  ['file_write', '写入文件'], ['write_file', '写入文件'],
  ['file_patch', '修改文件'], ['apply_patch', '修改文件'], ['edit_file', '修改文件'],
  ['file_delete', '删除文件'], ['delete_file', '删除文件'],
  ['list_dir', '浏览目录'], ['list_directory', '浏览目录'],
  ['file_search', '搜索文件'], ['find_files', '搜索文件'], ['find_by_name', '搜索文件'],
  ['search_grep', '搜索内容'], ['grep_search', '搜索内容'],
  ['code_outline', '查看代码结构'], ['code_index', '检索代码索引'], ['code_search', '检索代码索引'],
  ['workspace_open', '打开工作区'],
  // 终端与执行
  ['terminal_start', '启动终端'], ['terminal_wait', '等待终端'], ['terminal_read', '读取终端'],
  ['terminal_write', '写入终端'], ['terminal_stop', '停止终端'], ['terminal_kill', '停止终端'],
  ['terminal_close', '停止终端'], ['terminal_list', '查看终端列表'], ['terminal_execute', '执行终端命令'],
  ['run_command', '执行命令'], ['run_code', '运行代码'],
  // 任务、目标与工作流
  ['manage_tasks', '管理单据'], ['task_get', '查看单据'], ['task_list', '查看任务列表'],
  ['task_claim', '认领任务'], ['task_comment', '添加留言'], ['task_update', '更新任务'],
  ['task_goal_start', '启动任务目标'], ['manage_pipeline', '管理工作流'], ['task_pipeline_checker', '检查工作流'],
  ['todo_read', '查看待办'], ['todo_write', '更新待办'], ['todo_check', '勾选待办'],
  ['goal_read', '查看目标'], ['goal_update', '更新目标'], ['goal_resume', '恢复目标'],
  ['goal_create', '创建目标'], ['goal_complete', '完成目标'],
  // 智能体协作与消息
  ['manage_agents', '管理协作团队'], ['spawn_sub_agent', '指派助手'], ['invoke_subagent', '指派助手'],
  ['query_sub_agents', '查询子智能体'], ['manage_subagents', '管理子智能体'],
  ['agent_orchestration', '智能体编排'], ['agent_status', '查看智能体状态'], ['agent_diagnostics', '智能体诊断'],
  ['agent_skill', '加载技能说明'], ['design_council', '方案评审'], ['context_handoff', '上下文交接'],
  ['send_message', '发送消息'], ['receive_messages', '接收消息'], ['send_voice', '发送语音'],
  ['hub_whoami', '查看身份'], ['hub_list_peers', '查看协作成员'], ['hub_send_message', '发送协作消息'],
  ['hub_read_inbox', '查看协作收件箱'], ['hub_submit_handoff', '提交交接'],
  // 记忆、会话与检索
  ['search_memory', '检索记忆'], ['save_memory', '保存记忆'], ['manage_memory', '管理记忆'],
  ['grep_memory', '搜索记忆'], ['query_sessions', '查询会话'], ['query_session_logs', '查询会话日志'],
  ['search_tools', '查找工具'], ['web_search', '搜索网页'], ['http_fetch', '获取网页'], ['web_fetch', '获取网页'],
  // 版本控制、插件、视觉与系统运维
  ['git_status', '查看代码状态'], ['git_diff', '查看代码差异'], ['git_log', '查看提交记录'],
  ['git_commit', '提交代码'], ['git_branch', '管理分支'],
  ['plugin_catalog', '查看插件目录'], ['plugin_search', '搜索插件'], ['plugin_load', '加载插件'],
  ['plugin_unload', '卸载插件'], ['plugin_import', '导入插件'], ['plugin_uninstall', '移除插件'],
  ['plugin_diagnostics', '插件诊断'], ['skill_hub', '技能中心'], ['event_subscribe', '订阅事件'],
  ['list_llm_providers', '查看模型列表'], ['cli_quota', '查询额度'], ['sleep', '等待休眠'],
  ['generate_image', '生成图片'], ['preview_image', '预览图片'],
  ['computer_snapshot', '截取画面'], ['request_visual_snapshot', '截取画面'], ['computer_act', '操控界面'],
  ['security_scan', '安全扫描'], ['decompile_inspect', '反编译检查'],
  ['codex_task_start', '启动代码任务'], ['codex_task_get', '查看代码任务'],
  ['codex_task_reply', '回复代码任务'], ['codex_task_cancel', '取消代码任务'],
  ['pudding_build_restart', '构建并重启'], ['pudding_restart_get', '查看重启状态'],
  ['pudding_self_heal_start', '启动自愈流程'], ['request_tool_approval', '申请操作许可'],
  // 事件与系统枚举
  ['agent_message', '智能体消息'], ['tool_call', '使用工具'], ['tool_result', '工具结果'],
  ['task.assignment_rejected', '退回指派'], ['task.created', '新建任务'], ['task.completed', '完成任务'],
  ['built_in', '内置'], ['audit_agent', '审计智能体'], ['general', '常规任务'],
]);

export function systemLabel(value: unknown, fallback = '其他操作') {
  return typeof value === 'string' ? names.get(value) ?? plainText(value, fallback) : fallback;
}

/**
 * 工具调用行与过程摘要专用的工具名称展示：
 * 1) 优先映射全部已登记内置 / Hub 工具的直观中文名（兼容 MCP 前缀）；
 * 2) 未登记的外部 / MCP 工具保留真实工具名，绝不用错误码正则把带 `_` 的工具名洗成笼统的「工具调用」；
 * 3) 仅拦截空值、JSON dump 与错误栈。
 */
export function toolDisplayName(value: unknown, fallback = '工具调用'): string {
  if (typeof value !== 'string') return fallback;
  const raw = value.trim();
  if (!raw) return fallback;
  const direct = names.get(raw) ?? names.get(raw.toLowerCase());
  if (direct) return direct;
  const mcpDouble = /^mcp__([^_]+(?:-[^_]+)*)__(.+)$/i.exec(raw);
  if (mcpDouble) {
    const inner = mcpDouble[2].trim();
    const mapped = names.get(inner) ?? names.get(inner.toLowerCase());
    if (mapped) return mapped;
    return inner || fallback;
  }
  const mcpSingle = /^mcp_puddinghub_(.+)$/i.exec(raw);
  if (mcpSingle) {
    const inner = mcpSingle[1].trim();
    const mapped = names.get(inner) ?? names.get(inner.toLowerCase());
    if (mapped) return mapped;
    return inner || fallback;
  }
  if (/^[{[]|^\s*(?:Error:|at \w+\.)/i.test(raw)) return fallback;
  return raw;
}
