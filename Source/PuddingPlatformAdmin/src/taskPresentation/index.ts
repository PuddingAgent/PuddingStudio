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
]);

const technical = /[a-z][a-z\d]*_[a-z\d_]+|\b(?:forbidden|unauthorized|EPERM|EACCES|ERR_[A-Z]+)\b|cli\.exit|(?:gate|task):\/\/|\{\s*(?:"|})|\[\s*(?:["{\]\d\[-]|true\b|false\b|null\b)|^\s*(?:Error:|at \w+\.)/i;

export function plainText(value: unknown, fallback = '操作未完成，请刷新后重试。'): string {
  if (typeof value !== 'string' || !value.trim()) return fallback;
  const text = value.trim();
  const known = messages.get(text.toLowerCase());
  if (known) return known;
  if (!technical.test(text)) return text;
  if (text.startsWith('{')) {
    try {
      const data = JSON.parse(text);
      const reason = data?.message ?? data?.title ?? data?.code;
      if (typeof reason === 'string' && !reason.trim().startsWith('{')) return plainText(reason, fallback);
    } catch { /* Partial response. */ }
  }
  return fallback;
}

type Prompt = {
  kind: 'start' | 'handoff' | 'reply' | 'decision' | 'tool' | 'accept' | 'approval' | 'gap';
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
  ['file_search', '搜索文件'], ['spawn_sub_agent', '指派助手'], ['request_tool_approval', '申请操作许可'],
  ['web_search', '搜索网页'], ['read_file', '读取文件'], ['apply_patch', '修改文件'],
  ['file_read', '读取文件'], ['file_write', '写入文件'], ['file_patch', '修改文件'],
  ['list_dir', '浏览目录'], ['search_tools', '查找工具'], ['search_grep', '搜索内容'],
  ['send_message', '发送消息'], ['send_voice', '发送语音'], ['skill_hub', '技能中心'],
  ['task_get', '查看单据'], ['task_claim', '认领任务'], ['task_comment', '添加留言'],
  ['agent_message', '智能体消息'], ['tool_call', '使用工具'], ['tool_result', '工具结果'],
  ['task.assignment_rejected', '退回指派'], ['task.created', '新建任务'], ['task.completed', '完成任务'],
  ['built_in', '内置'], ['audit_agent', '审计智能体'], ['general', '常规任务'],
]);

export function systemLabel(value: unknown, fallback = '其他操作') {
  return typeof value === 'string' ? names.get(value) ?? plainText(value, fallback) : fallback;
}
