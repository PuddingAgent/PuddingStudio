import { request } from '@umijs/max';

// ── 移动设备绑定（国密 SM2）与用户设备管理 ──────────────────────────────

export interface MobileEnrollmentPayload {
  v: number;
  kind: 'pudding_device_enroll';
  server: string;
  enrollmentId: string;
  challenge: string;
  keyAlgorithm: 'sm2' | string;
  expiresAtUtc: string;
}

export type MobileEnrollmentStatus =
  | 'pending'
  | 'claimed'
  | 'approved'
  | 'rejected'
  | 'expired';

export interface MobileEnrollmentWebStatus {
  enrollmentId: string;
  status: MobileEnrollmentStatus;
  verificationCode?: string;
  deviceName?: string;
  platform?: string;
  appVersion?: string;
  keyAlgorithm?: string;
  keyFingerprint?: string;
  issuedDeviceId?: string;
  expiresAtUtc?: string;
}

export interface MobileDeviceDto {
  deviceId: string;
  qrLoginEnabled: boolean;
  userId?: string;
  userName?: string;
  userDisplayName?: string;
  deviceName: string;
  platform: string;
  appVersion?: string;
  keyAlgorithm: string;
  keyFingerprint: string;
  status: 'active' | 'revoked' | string;
  online?: boolean;
  lastSeenAtUtc?: string;
  lastIp?: string;
  createdAtUtc: string;
  revokedAtUtc?: string;
  revokedBy?: string;
}

export interface MobilePolicyDto {
  enabled: boolean;
  qrLoginEnabled: boolean;
  defaultServerUrl: string;
  allowLegacyEd25519?: boolean;
  accessTokenMinutes: number;
  refreshTokenDays: number;
  desktopEscalationDefaultSeconds: number;
  appOfflineFeishuFallbackSeconds: number;
}

export const DEFAULT_MOBILE_POLICY: MobilePolicyDto = {
  enabled: true,
  qrLoginEnabled: true,
  defaultServerUrl: 'https://pudding.morenote.top',
  allowLegacyEd25519: false,
  accessTokenMinutes: 15,
  refreshTokenDays: 30,
  desktopEscalationDefaultSeconds: 60,
  appOfflineFeishuFallbackSeconds: 30,
};

// ── 远程扫码登录（SM2 SSO） ─────────────────────────────────────────────

export interface QrLoginStartPayload {
  v: number;
  kind: 'pudding_web_login';
  server: string;
  loginId: string;
  challenge: string;
  expiresAtUtc: string;
}

export type QrLoginStatus =
  | 'pending'
  | 'confirmed'
  | 'rejected'
  | 'expired'
  | 'consumed';

export interface QrLoginStatusResponse {
  loginId: string;
  status: QrLoginStatus;
  token?: string;
  deviceName?: string;
  userName?: string;
  message?: string;
  expiresAtUtc?: string;
}

// ── 审批热点与临时放行租约 ──────────────────────────────────────────────

export interface ApprovalHotspotDto {
  hotspotId: string;
  workspaceId?: string;
  userId?: string;
  toolName: string;
  scope?: string;
  manualApproveCount: number;
  status: 'active' | 'promoted' | 'dismissed' | string;
  promotedRuleId?: string;
  lastOccurredAtUtc?: string;
  createdAtUtc?: string;
}

export interface ToolApprovalLeaseDto {
  leaseId: string;
  workspaceId?: string;
  userId?: string;
  agentId?: string;
  agentName?: string;
  taskId?: string;
  toolName: string;
  scopePattern?: string;
  leaseScope: 'agent_workspace_tool' | 'current_task' | string;
  expiresAtUtc?: string;
  revokedAtUtc?: string;
  createdFromApprovalId?: string;
  createdAtUtc: string;
}

// ── ask_user_question 智能体提问单 ──────────────────────────────────────

export type AgentQuestionItemKind = 'single_select' | 'multi_select' | 'free_text';

export interface AgentQuestionImageDto {
  url: string;
  caption?: string;
}

export interface AgentQuestionOptionDto {
  id: string;
  label: string;
  description?: string;
  recommended?: boolean;
}

export interface AgentQuestionItemDto {
  id: string;
  kind: AgentQuestionItemKind;
  prompt: string;
  required?: boolean;
  options?: AgentQuestionOptionDto[];
  allowOther?: boolean;
  placeholder?: string;
}

export interface AgentQuestionAnswerEntry {
  questionId: string;
  selectedOptionIds?: string[];
  otherText?: string;
  freeText?: string;
}

export interface AgentQuestionDto {
  questionId: string;
  workspaceId: string;
  agentId: string;
  agentName?: string;
  agentSourceKind?: 'api' | 'cli' | string;
  sessionId?: string;
  taskId?: string;
  title: string;
  description?: string;
  images?: AgentQuestionImageDto[];
  questions: AgentQuestionItemDto[];
  status: 'pending' | 'answered' | 'expired' | 'cancelled' | string;
  answer?: {
    answers?: AgentQuestionAnswerEntry[];
    overrideFeedback?: string;
  };
  resolvedByClient?: string;
  resolvedByUserId?: string;
  deliveryState?: 'woken' | 'queued' | string;
  createdAtUtc: string;
  answeredAtUtc?: string;
}

export interface AnswerAgentQuestionRequest {
  idempotencyKey: string;
  answers: AgentQuestionAnswerEntry[];
  overrideFeedback?: string;
}

export interface AnswerAgentQuestionResponse {
  questionId: string;
  status: string;
  deliveryState?: 'woken' | 'queued' | string;
  targetSessionId?: string;
  deliveredMessageId?: string;
}

// ── 4 档提醒偏好、焦点心跳与统一待办 ────────────────────────────────────

export type AttentionLevel = 'muted' | 'attention_only' | 'smart' | 'verbose';

export interface AttentionQuietHoursDto {
  enabled: boolean;
  start: string; // HH:mm
  end: string; // HH:mm
}

export interface AttentionPreferencesDto {
  level: AttentionLevel;
  soundVolume?: number;
  mutedUntilUtc?: string | null;
  desktopEscalationSeconds?: number;
  quietHours?: AttentionQuietHoursDto;
  lockScreenRedact?: boolean;
  channels?: {
    web?: boolean;
    mobileApp?: boolean;
    feishu?: boolean;
    sms?: boolean;
  };
}

export const DEFAULT_ATTENTION_PREFERENCES: Required<AttentionPreferencesDto> = {
  level: 'smart',
  soundVolume: 0.45,
  mutedUntilUtc: null,
  desktopEscalationSeconds: 60,
  quietHours: {
    enabled: false,
    start: '22:00',
    end: '08:30',
  },
  lockScreenRedact: true,
  channels: {
    web: true,
    mobileApp: true,
    feishu: true,
    sms: false,
  },
};

export interface AttentionInboxApprovalItem {
  approvalId: string;
  workspaceId?: string;
  sessionId?: string;
  agentId?: string;
  agentName?: string;
  toolName: string;
  description: string;
  riskLevel?: 'low' | 'medium' | 'high' | 'critical';
  arguments?: Record<string, unknown>;
  requestedAtUtc?: string;
  expiresAtUtc?: string;
}

export interface AttentionInboxDto {
  questions: AgentQuestionDto[];
  approvals: AttentionInboxApprovalItem[];
  taskConfirmations: Array<{
    confirmationId?: string;
    sessionId?: string;
    taskId: string;
    title: string;
    workspaceId?: string;
    reason?: string;
    kind?: string;
    createdAtUtc?: string;
  }>;
  blockedAlerts: Array<{
    alertId?: string;
    taskId?: string;
    title: string;
    reason?: string;
    createdAtUtc?: string;
  }>;
  approvalHotspots: ApprovalHotspotDto[];
}

export interface PresenceHeartbeatRequest {
  deviceId: string;
  clientKind: 'web' | 'desktop' | 'mobile_app';
  focusState: 'focused' | 'background' | 'idle';
  activeWorkspaceId?: string;
  activeSessionId?: string;
  activeTaskId?: string;
}

// ── 辅助解包 ────────────────────────────────────────────────────────────

function unwrapList<T>(res: T[] | { items?: T[] } | null | undefined): T[] {
  if (Array.isArray(res)) return res;
  if (res && Array.isArray(res.items)) return res.items;
  return [];
}

export function isAlreadyResolvedConflict(error: unknown): {
  resolved: boolean;
  resolvedByClient?: string;
  resolvedAtUtc?: string;
  message?: string;
} {
  const resp = (
    error as {
      response?: {
        status?: number;
        data?: {
          code?: string;
          errorCode?: string;
          resolvedByClient?: string;
          resolvedAtUtc?: string;
          message?: string;
        };
      };
    }
  )?.response;
  if (
    resp?.status === 409 &&
    (resp.data?.code === 'already_resolved' ||
      resp.data?.errorCode === 'already_resolved')
  ) {
    return {
      resolved: true,
      resolvedByClient: ['mobile', 'mobile_app'].includes(resp.data.resolvedByClient ?? '')
        ? '手机端'
        : resp.data.resolvedByClient === 'web' ? '网页端' : resp.data.resolvedByClient,
      resolvedAtUtc: resp.data.resolvedAtUtc,
      message: resp.data.message,
    };
  }
  return { resolved: false };
}

// ── API 函数 ────────────────────────────────────────────────────────────

export function createMobileEnrollment(workspaceId?: string) {
  return request<MobileEnrollmentPayload>('/api/mobile/enrollments', {
    method: 'POST',
    data: workspaceId ? { workspaceId } : {},
    skipErrorHandler: true,
  });
}

export function getMobileEnrollmentWebStatus(enrollmentId: string) {
  return request<MobileEnrollmentWebStatus>(
    `/api/mobile/enrollments/${encodeURIComponent(enrollmentId)}/web-status`,
    { method: 'GET', skipErrorHandler: true },
  );
}

export function approveMobileEnrollment(enrollmentId: string) {
  return request<{ status: string; deviceId?: string }>(
    `/api/mobile/enrollments/${encodeURIComponent(enrollmentId)}/approve`,
    { method: 'POST', data: {}, skipErrorHandler: true },
  );
}

export function rejectMobileEnrollment(enrollmentId: string) {
  return request<{ status: string }>(
    `/api/mobile/enrollments/${encodeURIComponent(enrollmentId)}/reject`,
    { method: 'POST', data: {}, skipErrorHandler: true },
  );
}

export async function listMyMobileDevices(): Promise<MobileDeviceDto[]> {
  const res = await request<MobileDeviceDto[] | { items?: MobileDeviceDto[] }>(
    '/api/me/devices',
    { method: 'GET', skipErrorHandler: true },
  );
  return unwrapList(res);
}

export function setDeviceQrLogin(deviceId: string, enabled: boolean) {
  return request<{ deviceId: string; qrLoginEnabled: boolean }>(
    `/api/me/devices/${encodeURIComponent(deviceId)}/qr-login`,
    { method: 'PUT', data: { enabled }, skipErrorHandler: true },
  );
}

export function revokeMyMobileDevice(deviceId: string) {
  return request<void>(`/api/me/devices/${encodeURIComponent(deviceId)}`, {
    method: 'DELETE',
    skipErrorHandler: true,
  });
}

export function createQrLogin() {
  return request<QrLoginStartPayload>('/api/auth/qr-login', {
    method: 'POST',
    data: {},
    skipErrorHandler: true,
  });
}

export function getQrLoginStatus(loginId: string) {
  return request<QrLoginStatusResponse>(
    `/api/auth/qr-login/${encodeURIComponent(loginId)}/status`,
    { method: 'GET', skipErrorHandler: true },
  );
}

export async function listAdminMobileDevices(params?: {
  userId?: string;
  status?: string;
  keyword?: string;
}): Promise<MobileDeviceDto[]> {
  const res = await request<MobileDeviceDto[] | { items?: MobileDeviceDto[] }>(
    '/api/admin/mobile-devices',
    { method: 'GET', params, skipErrorHandler: true },
  );
  return unwrapList(res);
}

export function revokeAdminMobileDevice(deviceId: string) {
  return request<void>(
    `/api/admin/mobile-devices/${encodeURIComponent(deviceId)}`,
    { method: 'DELETE', skipErrorHandler: true },
  );
}

export async function getAdminMobilePolicy(): Promise<MobilePolicyDto> {
  const res = await request<Partial<MobilePolicyDto>>(
    '/api/admin/mobile-policy',
    { method: 'GET', skipErrorHandler: true },
  );
  return { ...DEFAULT_MOBILE_POLICY, ...(res ?? {}) };
}

export function updateAdminMobilePolicy(policy: MobilePolicyDto) {
  return request<MobilePolicyDto>('/api/admin/mobile-policy', {
    method: 'PUT',
    data: policy,
    skipErrorHandler: true,
  });
}

export async function listApprovalHotspots(params?: {
  workspaceId?: string;
  status?: string;
}): Promise<ApprovalHotspotDto[]> {
  const res = await request<
    ApprovalHotspotDto[] | { items?: ApprovalHotspotDto[] }
  >('/api/me/approval-hotspots', {
    method: 'GET',
    params,
    skipErrorHandler: true,
  });
  return unwrapList(res);
}

export function promoteApprovalHotspot(req: {
  hotspotId: string;
  scope?: string;
  workspaceId?: string;
}) {
  return request<{ ruleId?: string; status?: string }>(
    '/api/approval-rules/promote',
    { method: 'POST', data: req, skipErrorHandler: true },
  );
}

export function dismissApprovalHotspot(hotspotId: string) {
  return request<{ status?: string }>(
    `/api/me/approval-hotspots/${encodeURIComponent(hotspotId)}/dismiss`,
    { method: 'POST', data: {}, skipErrorHandler: true },
  );
}

export async function listToolApprovalLeases(params?: {
  workspaceId?: string;
}): Promise<ToolApprovalLeaseDto[]> {
  const res = await request<
    ToolApprovalLeaseDto[] | { items?: ToolApprovalLeaseDto[] }
  >('/api/tool-approval/leases', {
    method: 'GET',
    params,
    skipErrorHandler: true,
  });
  return unwrapList(res);
}

export function revokeToolApprovalLease(leaseId: string) {
  return request<void>(
    `/api/tool-approval/leases/${encodeURIComponent(leaseId)}`,
    { method: 'DELETE', skipErrorHandler: true },
  );
}

export async function listMyAgentQuestions(params?: {
  workspaceId?: string;
  status?: string;
}): Promise<AgentQuestionDto[]> {
  const res = await request<
    AgentQuestionDto[] | { items?: AgentQuestionDto[] }
  >('/api/me/questions', {
    method: 'GET',
    params,
    skipErrorHandler: true,
  });
  return unwrapList(res);
}

export function getAgentQuestion(questionId: string) {
  return request<AgentQuestionDto>(
    `/api/me/questions/${encodeURIComponent(questionId)}`,
    { method: 'GET', skipErrorHandler: true },
  );
}

export function answerAgentQuestion(
  questionId: string,
  req: AnswerAgentQuestionRequest,
) {
  return request<AnswerAgentQuestionResponse>(
    `/api/me/questions/${encodeURIComponent(questionId)}/answer`,
    { method: 'POST', data: req, skipErrorHandler: true },
  );
}

export async function getAttentionPreferences(
  local: AttentionPreferencesDto = DEFAULT_ATTENTION_PREFERENCES,
): Promise<AttentionPreferencesDto> {
  const res = await request<Partial<AttentionPreferencesDto>>(
    '/api/me/attention-preferences',
    { method: 'GET', skipErrorHandler: true },
  );
  const channels = res?.channels;
  // The server returns a populated record even before the first save. Web
  // saves use a channel object. Only treat the full untouched shape as unset.
  const serverDefault =
    res?.level === 'muted' &&
    Array.isArray(channels) &&
    channels.length === 1 &&
    channels[0] === 'mobile_app' &&
    res.soundVolume === 0.45 &&
    !res.mutedUntilUtc &&
    res.lockScreenRedact === true &&
    res.quietHours?.enabled === false &&
    res.quietHours.start === '22:30' &&
    res.quietHours.end === '08:00';
  return {
    ...DEFAULT_ATTENTION_PREFERENCES,
    ...(res ?? {}),
    level: serverDefault ? local.level : res?.level ?? local.level,
    soundVolume:
      (serverDefault ? undefined : res?.soundVolume) ??
      local.soundVolume ??
      DEFAULT_ATTENTION_PREFERENCES.soundVolume,
    mutedUntilUtc:
      serverDefault || !res || !('mutedUntilUtc' in res)
        ? local.mutedUntilUtc
        : res.mutedUntilUtc,
    quietHours: {
      ...DEFAULT_ATTENTION_PREFERENCES.quietHours,
      ...local.quietHours,
      ...(!serverDefault && res?.quietHours),
    },
    channels: {
      ...DEFAULT_ATTENTION_PREFERENCES.channels,
      ...local.channels,
      ...(Array.isArray(channels)
        ? { mobileApp: channels.includes('mobile_app'), feishu: channels.includes('feishu'), sms: channels.includes('sms') }
        : channels),
    },
  };
}

export function updateAttentionPreferences(prefs: AttentionPreferencesDto) {
  return request<AttentionPreferencesDto>('/api/me/attention-preferences', {
    method: 'PUT',
    data: prefs,
    skipErrorHandler: true,
  });
}

export async function getAttentionInbox(params?: {
  workspaceId?: string;
}): Promise<AttentionInboxDto> {
  const res = await request<Partial<AttentionInboxDto>>(
    '/api/me/attention-inbox',
    { method: 'GET', params, skipErrorHandler: true },
  );
  return {
    questions: res?.questions ?? [],
    approvals: res?.approvals ?? [],
    taskConfirmations: res?.taskConfirmations ?? [],
    blockedAlerts: res?.blockedAlerts ?? [],
    approvalHotspots: res?.approvalHotspots ?? [],
  };
}

export function sendPresenceHeartbeat(payload: PresenceHeartbeatRequest) {
  return request<void>('/api/me/presence/heartbeat', {
    method: 'POST',
    data: payload,
    skipErrorHandler: true,
  });
}
