import { request } from '@umijs/max';

// ─── KeyVault Types ──────────────────────────────────────────────

export interface KeyVaultSecretDto {
  id: number;
  keyVaultId: string;
  name: string;
  description?: string;
  category: string;
  tags: string[];
  createdAt: string;
  updatedAt?: string;
}

export interface KeyVaultSecretDetailDto extends KeyVaultSecretDto {
  value?: string;
}

/** 单条密钥的使用情况。没有密钥值，也没有它的哈希。 */
export interface KeyVaultUsageEntryDto {
  name: string;
  referenceCount: number;
  referencedBy: string[];
  duplicateGroupId?: string | null;
}

export interface KeyVaultUsageReportDto {
  totalEntries: number;
  orphanCount: number;
  duplicateGroupCount: number;
  entries: KeyVaultUsageEntryDto[];
}

export interface CreateKeyVaultSecretRequest {
  name: string;
  value: string;
  description?: string;
  category: string;
  tags?: string[];
}

export interface UpdateKeyVaultSecretRequest {
  name: string;
  value?: string;
  description?: string;
  category: string;
  tags?: string[];
}

export interface KeyVaultTextTransformRequest {
  text: string;
}

export interface KeyVaultTextTransformResponse {
  text: string;
}

// ─── KeyVault API ────────────────────────────────────────────────

export async function listKeyVaultSecrets(): Promise<KeyVaultSecretDto[]> {
  return request('/api/keyvault/secrets', { method: 'GET' });
}

/** 每条密钥被哪些配置引用、是不是孤儿、有没有同值重复。不含密钥值。 */
export async function getKeyVaultUsage(): Promise<KeyVaultUsageReportDto> {
  return request('/api/keyvault/usage', { method: 'GET' });
}

export async function createKeyVaultSecret(
  req: CreateKeyVaultSecretRequest,
): Promise<KeyVaultSecretDto> {
  return request('/api/keyvault/secrets', { method: 'POST', data: req });
}

export async function updateKeyVaultSecret(
  keyVaultId: string,
  req: UpdateKeyVaultSecretRequest,
): Promise<KeyVaultSecretDto> {
  return request(`/api/keyvault/secrets/${encodeURIComponent(keyVaultId)}`, {
    method: 'PUT',
    data: req,
  });
}

export async function getKeyVaultSecret(
  keyVaultId: string,
  confirm = true,
): Promise<KeyVaultSecretDetailDto> {
  const qs = `?confirm=${confirm ? 'true' : 'false'}`;
  return request(`/api/keyvault/secrets/${encodeURIComponent(keyVaultId)}${qs}`, { method: 'GET' });
}

export async function deleteKeyVaultSecret(keyVaultId: string): Promise<void> {
  return request(`/api/keyvault/secrets/${encodeURIComponent(keyVaultId)}`, { method: 'DELETE' });
}

export async function injectKeyVaultText(
  req: KeyVaultTextTransformRequest,
): Promise<KeyVaultTextTransformResponse> {
  return request('/api/keyvault/inject', { method: 'POST', data: req });
}

export async function stripKeyVaultText(
  req: KeyVaultTextTransformRequest,
): Promise<KeyVaultTextTransformResponse> {
  return request('/api/keyvault/strip', { method: 'POST', data: req });
}

// ─── Tool Approval Governance ───────────────────────────────────

// 来源枚举必须与后端 ToolApprovalAllowlistRuleSource 保持同步：
// BuiltIn=0 / AuditAgent=1 / Human=2 / **Classifier=3**（后端 34e41dfb 追加）。
// 漏掉 classifier 会让「分类器落的规则」在管理端丢失来源标识（无标签文案/无配色/无法筛选）。
export type ToolApprovalAllowlistSource = 'built_in' | 'audit_agent' | 'human' | 'classifier';
export type ToolApprovalAllowlistStatus = 'enabled' | 'disabled';

export interface ToolApprovalAllowlistRuleDto {
  ruleId: string;
  workspaceId?: string;
  toolId: string;
  command?: string;
  argumentsJson?: string;
  source: ToolApprovalAllowlistSource;
  status: ToolApprovalAllowlistStatus;
  approvedByAgentInstanceId?: string;
  approvedByUserId?: string;
  approvalTicketId?: string;
  reason?: string;
  createdAtUtc: string;
  updatedAtUtc?: string;
  disabledAtUtc?: string;
  hitCount: number;
  lastHitAtUtc?: string;
}

export interface ToolApprovalAllowlistRuleMutation {
  workspaceId?: string;
  toolId: string;
  command?: string;
  argumentsJson?: string;
  source: ToolApprovalAllowlistSource;
  status: ToolApprovalAllowlistStatus;
  approvedByAgentInstanceId?: string;
  approvedByUserId?: string;
  approvalTicketId?: string;
  reason?: string;
}

export interface ToolApprovalAuditEventDto {
  eventId: string;
  eventType: string;
  workspaceId?: string;
  sessionId?: string;
  agentInstanceId?: string;
  userId?: string;
  toolId?: string;
  command?: string;
  argumentsJson?: string;
  originalCommand?: string;
  originalArgumentsJson?: string;
  ticketId?: string;
  allowlistRuleId?: string;
  allowlistRuleCommand?: string;
  allowlistRuleArgumentsJson?: string;
  allowlistRuleHitCount?: number;
  decision?: string;
  source?: ToolApprovalAllowlistSource;
  reviewerModel?: string;
  reason?: string;
  createdAtUtc: string;
}

export interface ToolApprovalStatsDto {
  ticketSubmittedCount: number;
  ticketApprovedCount: number;
  ticketDeniedCount: number;
  ticketNeedHumanCount: number;
  ticketMatchedCount?: number;
  ticketConsumedCount?: number;
  ticketMismatchCount?: number;
  implicitApprovedCount?: number;
  implicitDeniedCount?: number;
  allowlistHitCount: number;
  allowlistRuleCount: number;
  enabledAllowlistRuleCount: number;
  builtInAllowlistRuleCount: number;
  dynamicAllowlistRuleCount: number;
}

export async function listToolApprovalAllowlist(params?: {
  workspaceId?: string;
  toolId?: string;
  status?: ToolApprovalAllowlistStatus;
}): Promise<{ items: ToolApprovalAllowlistRuleDto[] }> {
  return request('/api/tool-approval/allowlist', { method: 'GET', params });
}

export async function createToolApprovalAllowlistRule(
  req: ToolApprovalAllowlistRuleMutation,
): Promise<ToolApprovalAllowlistRuleDto> {
  return request('/api/tool-approval/allowlist', { method: 'POST', data: req });
}

export async function updateToolApprovalAllowlistRule(
  ruleId: string,
  req: ToolApprovalAllowlistRuleMutation,
): Promise<ToolApprovalAllowlistRuleDto> {
  return request(`/api/tool-approval/allowlist/${encodeURIComponent(ruleId)}`, {
    method: 'PUT',
    data: req,
  });
}

export async function disableToolApprovalAllowlistRule(ruleId: string): Promise<void> {
  return request(`/api/tool-approval/allowlist/${encodeURIComponent(ruleId)}`, {
    method: 'DELETE',
  });
}

export async function listToolApprovalAuditEvents(params?: {
  workspaceId?: string;
  toolId?: string;
  eventType?: string;
  limit?: number;
}): Promise<{ items: ToolApprovalAuditEventDto[] }> {
  return request('/api/tool-approval/audit-events', { method: 'GET', params });
}

export async function getToolApprovalStats(): Promise<ToolApprovalStatsDto> {
  return request('/api/tool-approval/stats', { method: 'GET' });
}

// ─── Classifier Health API（安全分类器方案 v2 §8.2 / §10 D6，切片 S6b-2 消费）──

// 健康档位：后端 ClassifierHealth 枚举的稳定小写字符串（wire 不暴露数值）。
// 服务端权威（§8.2 硬性要求）：前端只透传该档位，不得由本地状态推断或伪造；
// 未知（unknown / configured=false / 请求失败）一律不得当作健康。
export type ClassifierHealthState = 'unknown' | 'healthy' | 'degraded' | 'unavailable';

export interface ClassifierHealthItemDto {
  classifierId: string;
  health: ClassifierHealthState;
  detail?: string;
  consecutiveFailures: number;
  lastCheckedAtUtc?: string;
  lastLatencyMs?: number;
}

export interface ClassifierHealthSnapshotDto {
  configured: boolean;
  classifiers: ClassifierHealthItemDto[];
}

/** 读取分类器健康只读快照（端点 [Authorize]，令牌由全局请求拦截器注入）。 */
export async function getClassifierHealth(): Promise<ClassifierHealthSnapshotDto> {
  return request('/api/classifier-health', { method: 'GET' });
}

// ─── Session Tool Approval Decision API (P0#1 审批卡片 + 临时租约/自演进规则) ──

export type SessionApprovalDecision =
  | 'allow_once'
  | 'always_allow'
  | 'deny'
  | 'approve'
  | 'approve_lease'
  | 'reject';

export type ApprovalLeaseScope = 'agent_workspace_tool' | 'current_task';

export interface SessionApprovalDecisionRequest {
  approvalId: string;
  decision: SessionApprovalDecision;
  reason?: string;
  comment?: string;
  leaseMinutes?: 15 | 30 | 60;
  leaseScope?: ApprovalLeaseScope;
  suggestAutoRule?: boolean;
  idempotencyKey?: string;
}

export interface SessionApprovalDecisionResult {
  approvalId: string;
  status: 'approved' | 'denied';
  decision: SessionApprovalDecision;
  leaseId?: string;
}

/** 提交工具审批决策（允许一次 / 始终允许 / 拒绝）。 */
export async function decideSessionApproval(
  sessionId: string,
  req: SessionApprovalDecisionRequest,
): Promise<SessionApprovalDecisionResult> {
  return request(`/api/sessions/${encodeURIComponent(sessionId)}/decide`, {
    method: 'POST',
    data: req,
  });
}

// ─── Session Plan Decision API (P1#5 Plan 模式卡片) ─────────────

export type SessionPlanDecision =
  | 'approve_and_build'
  | 'manual'
  | 'keep_planning';

export interface SessionPlanStepRequest {
  id: string;
  title: string;
  description?: string;
}

export interface SessionPlanDecisionRequest {
  planId: string;
  decision: SessionPlanDecision;
  /** 用户编辑/排序后的最终步骤（可选）。 */
  steps?: SessionPlanStepRequest[];
}

export interface SessionPlanDecisionResult {
  planId: string;
  status: 'finalized';
  decision: SessionPlanDecision;
}

/** 提交计划决定（批准并构建 / 逐步执行 / 继续完善计划）。 */
export async function decideSessionPlan(
  sessionId: string,
  req: SessionPlanDecisionRequest,
): Promise<SessionPlanDecisionResult> {
  return request(`/api/sessions/${encodeURIComponent(sessionId)}/plan-decide`, {
    method: 'POST',
    data: req,
  });
}

// ─── Access Token Management（ADR-075 第三方任务看板凭据）──────────────

export type ExternalAccessTokenStatusWire =
  | 'Active'
  | 'Expired'
  | 'Revoked'
  | 'OwnerDisabled';

export interface ExternalAccessTokenDto {
  tokenId: string;
  keyId: string;
  displayPrefix: string;
  name: string;
  ownerUserId: string;
  version: number;
  createdAtUtc: string;
  expiresAtUtc: string;
  revokedAtUtc?: string | null;
  revokedByUserId?: string | null;
  revocationReason?: string | null;
  lastUsedAtUtc?: string | null;
  scopes: string[];
  workspaces: string[];
  status: ExternalAccessTokenStatusWire;
}

/** 创建响应是唯一包含 accessToken 明文的响应；关闭 Secret Modal 后不可恢复。 */
export interface CreatedAccessTokenDto extends ExternalAccessTokenDto {
  accessToken: string;
}

export interface ExternalAccessTokenListResult {
  items: ExternalAccessTokenDto[];
  total: number;
  page: number;
  pageSize: number;
}

export interface ListAccessTokensParams {
  status?: ExternalAccessTokenStatusWire;
  ownerUserId?: string;
  workspaceId?: string;
  scope?: string;
  page?: number;
  pageSize?: number;
}

export interface CreateAccessTokenRequest {
  name: string;
  workspaceIds: string[];
  scopes: string[];
  lifetimeDays?: number;
}

export interface RenameAccessTokenRequest {
  name: string;
  expectedVersion: number;
}

export interface RevokeAccessTokenRequest {
  expectedVersion: number;
  reason?: string;
}

export interface ExternalApiStatusDto {
  enabled: boolean;
  publicBaseUrl?: string | null;
  requireHttps: boolean;
  defaultTokenLifetimeDays: number;
  maxTokenLifetimeDays: number;
  maxActiveTokensPerOwner: number;
  boundBaseUrl: string;
}

export async function getExternalApiStatus(): Promise<ExternalApiStatusDto> {
  return request('/api/admin/access-tokens/status', { method: 'GET' });
}

export async function listAccessTokens(
  params?: ListAccessTokensParams,
): Promise<ExternalAccessTokenListResult> {
  return request('/api/admin/access-tokens', { method: 'GET', params });
}

export async function createAccessToken(
  req: CreateAccessTokenRequest,
): Promise<CreatedAccessTokenDto> {
  return request('/api/admin/access-tokens', { method: 'POST', data: req });
}

export async function getAccessTokenDetail(
  tokenId: string,
): Promise<ExternalAccessTokenDto> {
  return request(
    `/api/admin/access-tokens/${encodeURIComponent(tokenId)}`,
    { method: 'GET' },
  );
}

export async function renameAccessToken(
  tokenId: string,
  req: RenameAccessTokenRequest,
): Promise<ExternalAccessTokenDto> {
  return request(
    `/api/admin/access-tokens/${encodeURIComponent(tokenId)}`,
    { method: 'PATCH', data: req },
  );
}

export async function revokeAccessToken(
  tokenId: string,
  req: RevokeAccessTokenRequest,
): Promise<ExternalAccessTokenDto> {
  return request(
    `/api/admin/access-tokens/${encodeURIComponent(tokenId)}/revoke`,
    { method: 'POST', data: req },
  );
}
