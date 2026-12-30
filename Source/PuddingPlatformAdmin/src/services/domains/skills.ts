import { request } from '@umijs/max';

export * from './skills/plugins';

// ─── Skill Package Types ──────────────────────────────────────────

export interface SkillPackageDto {
  id: number;
  skillPackageId: string;
  name: string;
  description?: string;
  version: string;
  fileName: string;
  fileSizeBytes: number;
  contentType: string;
  isEnabled: boolean;
  sortOrder: number;
  createdAt: string;
  updatedAt: string;
}

export interface UpdateSkillPackageRequest {
  name: string;
  description?: string;
  isEnabled: boolean;
  sortOrder: number;
}

// ─── Skill Package API ────────────────────────────────────────────

export async function listSkillPackages(enabledOnly?: boolean): Promise<SkillPackageDto[]> {
  const url = enabledOnly ? '/api/skill-packages?enabledOnly=true' : '/api/skill-packages';
  return request(url, { method: 'GET' });
}

export async function getSkillPackage(skillPackageId: string): Promise<SkillPackageDto> {
  return request(`/api/skill-packages/${encodeURIComponent(skillPackageId)}`, { method: 'GET' });
}

export async function createSkillPackage(formData: FormData): Promise<SkillPackageDto> {
  return request('/api/skill-packages', { method: 'POST', data: formData, requestType: 'form' });
}

export async function updateSkillPackage(
  skillPackageId: string,
  req: UpdateSkillPackageRequest,
): Promise<SkillPackageDto> {
  return request(`/api/skill-packages/${encodeURIComponent(skillPackageId)}`, {
    method: 'PUT',
    data: req,
  });
}

export async function updateSkillPackageFile(
  skillPackageId: string,
  formData: FormData,
): Promise<SkillPackageDto> {
  return request(`/api/skill-packages/${encodeURIComponent(skillPackageId)}/file`, {
    method: 'PUT',
    data: formData,
    requestType: 'form',
  });
}

export async function deleteSkillPackage(skillPackageId: string): Promise<void> {
  return request(`/api/skill-packages/${encodeURIComponent(skillPackageId)}`, { method: 'DELETE' });
}

export async function getSkillPackageDownloadUrl(skillPackageId: string): Promise<{ url: string }> {
  return request(`/api/skill-packages/${encodeURIComponent(skillPackageId)}/download-url`, { method: 'GET' });
}

// ─── WorkspaceSkill types ─────────────────────────────────────

export interface WorkspaceSkillDto {
  skillId: string;
  name: string;
  description?: string;
  skillType: string;
  configJson?: string;
  isEnabled: boolean;
  createdAt: string;
  updatedAt: string;
}

export interface UpsertWorkspaceSkillRequest {
  name: string;
  description?: string;
  skillType: string;
  configJson?: string;
  isEnabled: boolean;
}

// ─── WorkspaceSkill API ───────────────────────────────────────

export async function listWorkspaceSkills(workspaceId: string): Promise<WorkspaceSkillDto[]> {
  return request(`/api/workspaces/${encodeURIComponent(workspaceId)}/skills`, { method: 'GET' });
}

export async function createWorkspaceSkill(workspaceId: string, req: UpsertWorkspaceSkillRequest): Promise<WorkspaceSkillDto> {
  return request(`/api/workspaces/${encodeURIComponent(workspaceId)}/skills`, { method: 'POST', data: req });
}

export async function updateWorkspaceSkill(workspaceId: string, skillId: string, req: UpsertWorkspaceSkillRequest): Promise<WorkspaceSkillDto> {
  return request(`/api/workspaces/${encodeURIComponent(workspaceId)}/skills/${encodeURIComponent(skillId)}`, {
    method: 'PUT', data: req,
  });
}

export async function deleteWorkspaceSkill(workspaceId: string, skillId: string): Promise<void> {
  return request(`/api/workspaces/${encodeURIComponent(workspaceId)}/skills/${encodeURIComponent(skillId)}`, { method: 'DELETE' });
}

// ─── Skill Hub API ─────────────────────────────────────────────
// 契约来源：Docs/12_features/SKILL-Hub技能中心与EVO-MAP设计方案-2026-09-21.md §5（冻结，不得改名）
// 函数签名：同文档 §7.2（冻结）；调用惯例与本文件既有段落完全一致。

export interface HubSkillSummaryDto {
  skillId: string;
  name: string;
  summary?: string | null;
  description?: string | null;
  tags: string[];
  keywords: string[];
  latestVersion: string;
  status: string;
  visibility: string;
  ownerWorkspaceId?: string | null;
  sourceAgentId?: string | null;
  originKind: string;
  versionCount: number;
  installCount: number;
  publishCount: number;
  latestContentHash?: string | null;
  createdAt: string;
  updatedAt: string;
}

export interface HubSkillVersionDto {
  skillId: string;
  version: string;
  contentHash: string;
  evolutionAction: string;
  parentVersion?: string | null;
  relatedSkillIds: string[];
  publishedByAgentId?: string | null;
  publishedByWorkspaceId?: string | null;
  publishNote?: string | null;
  contentBytes: number;
  createdAt: string;
}

/** 单版本全文（GET /skills/{skillId}/versions/{version} 额外返回 SkillMarkdown） */
export interface HubSkillVersionFullDto extends HubSkillVersionDto {
  skillMarkdown: string;
}

export interface HubSkillDetailDto {
  skill: HubSkillSummaryDto;
  versions: HubSkillVersionDto[];
  recentInstalls: HubSkillInstallDto[];
}

export interface HubSkillInstallDto {
  skillId: string;
  agentInstanceId: string;
  workspaceId?: string | null;
  installedVersion: string;
  contentHash?: string | null;
  installedBy: string;
  installedAt: string;
  updatedAt: string;
}

export interface HubSkillEventDto {
  id: number;
  skillId: string;
  version?: string | null;
  eventType: string;
  actorKind: string;
  actorId?: string | null;
  workspaceId?: string | null;
  payloadJson?: string | null;
  createdAt: string;
}

export interface HubSkillActionCountDto {
  action: string;
  count: number;
}

export interface HubSkillStatsDto {
  totalSkills: number;
  activeSkills: number;
  retiredSkills: number;
  totalVersions: number;
  totalInstalls: number;
  distinctAgents: number;
  evolvedSkills: number;
  evolutionActionCounts: HubSkillActionCountDto[];
  topInstalled: HubSkillSummaryDto[];
  generatedAt: string;
}

// ── EVO MAP ────────────────────────────────────────────────────

export interface EvoMapNodeDto {
  nodeId: string; // "{SkillId}@{Version}"
  skillId: string;
  version: string;
  evolutionAction: string;
  parentNodeId?: string | null; // null = 根节点
  name: string;
  status: string;
  publishedByAgentId?: string | null;
  createdAt: string;
  contentBytes: number;
  installCount: number;
}

export interface EvoMapEdgeDto {
  fromNodeId: string;
  toNodeId: string;
  action: string;
}

export interface EvoMapDto {
  nodes: EvoMapNodeDto[];
  edges: EvoMapEdgeDto[];
  generatedAt: string;
}

export interface HubSkillUpdateDto {
  skillId: string;
  name: string;
  installedVersion: string;
  latestVersion: string;
  latestEvolutionAction: string;
  latestPublishedAt: string;
  publishNote?: string | null;
}

// ── 请求体 / 查询参数 ──────────────────────────────────────────

export interface UpdateHubSkillMetaRequest {
  name?: string;
  summary?: string;
  description?: string;
  tags?: string[];
  keywords?: string[];
  status?: string;
  visibility?: string;
}

export interface ListHubSkillsParams {
  query?: string;
  tag?: string;
  status?: string;
  page?: number;
  pageSize?: number;
}

export interface ListHubInstallsParams {
  agentInstanceId?: string;
  skillId?: string;
  page?: number;
  pageSize?: number;
}

export interface ListHubEventsParams {
  skillId?: string;
  limit?: number;
}

// ── 函数（§7.2 冻结签名）─────────────────────────────────────

// ── 响应形状守卫（2026-09-21 白屏事故加固）────────────────────
// 背景：宿主 SPA 静态回退会把「未命中的 /api/* 路由」以 200 + text/html 返回。
// 前端若把该 HTML 字符串直接塞进数组状态，组件的 `.map()` 会抛
// `x.map is not a function` 并整页白屏，且错误信息完全不可读。
// 冻结签名不变，仅在 API 边界做一次形状断言，把「静默错值」升级为「可读异常」。

function describeShape(value: unknown): string {
  if (value === null) return 'null';
  if (value === undefined) return 'undefined';
  if (Array.isArray(value)) return 'array';
  if (typeof value === 'string') {
    const body = value.trim();
    if (body.startsWith('<')) {
      return `HTML 文本（${value.length} 字符，疑似 SPA 静态回退页）`;
    }
    return `字符串（${value.length} 字符）`;
  }
  return typeof value;
}

const SHAPE_HINT =
  '请确认该 API 端点已在当前宿主进程中生效；端点不存在时，请求可能被静态路由回退成 HTML。';

/** 把失败原因压成一行可读文本（含 HTTP 状态码），用于区分「端点未部署 / 未鉴权 / 回退成 HTML」。 */
function describeHttpError(err: unknown): string {
  const anyErr = err as {
    response?: { status?: number; headers?: Record<string, unknown>; data?: unknown };
    message?: string;
  };
  const status = anyErr?.response?.status;
  if (typeof status === 'number') {
    const rawCt = anyErr?.response?.headers?.['content-type'];
    const ct = typeof rawCt === 'string' ? ` ${rawCt}` : '';
    const body = anyErr?.response?.data ? ` 响应体：${describeShape(anyErr.response.data)}` : '';
    return `HTTP ${status}${ct}${body}`;
  }
  return anyErr?.message ? `无响应：${anyErr.message}` : '原因未知';
}

/**
 * SKILL Hub 统一请求入口：端点路径只写一次，失败时把「路径 + HTTP 状态码」写进错误文案，
 * 避免再出现「只报 HTML 字符数、需反推是哪个 URL」的排障成本。
 */
async function hubRequest<T>(
  path: string,
  label: string,
  shape: 'array' | 'object',
  options?: { method?: 'GET' | 'PATCH' | 'DELETE'; data?: unknown; params?: unknown },
): Promise<T> {
  let data: unknown;
  try {
    data = await request(path, {
      method: options?.method ?? 'GET',
      data: options?.data,
      params: options?.params,
    });
  } catch (err) {
    throw new Error(`${label}（${path}）：请求失败 —— ${describeHttpError(err)}。${SHAPE_HINT}`);
  }

  if (shape === 'array') {
    if (!Array.isArray(data)) {
      throw new Error(
        `${label}（${path}）：服务端返回的不是数组，实际为 ${describeShape(data)}。${SHAPE_HINT}`,
      );
    }
    return data as T;
  }

  if (data === null || typeof data !== 'object' || Array.isArray(data)) {
    throw new Error(
      `${label}（${path}）：服务端返回的不是对象，实际为 ${describeShape(data)}。${SHAPE_HINT}`,
    );
  }
  return data as T;
}

export async function getSkillHubStats(): Promise<HubSkillStatsDto> {
  return hubRequest<HubSkillStatsDto>('/api/skill-hub/stats', '加载概览指标', 'object');
}

export async function listHubSkills(params?: ListHubSkillsParams): Promise<HubSkillSummaryDto[]> {
  return hubRequest<HubSkillSummaryDto[]>('/api/skill-hub/skills', '加载技能库', 'array', {
    params,
  });
}

export async function getHubSkill(skillId: string): Promise<HubSkillDetailDto> {
  return hubRequest<HubSkillDetailDto>(
    `/api/skill-hub/skills/${encodeURIComponent(skillId)}`,
    '加载技能详情',
    'object',
  );
}

export async function getHubSkillVersion(
  skillId: string,
  version: string,
): Promise<HubSkillVersionFullDto> {
  return hubRequest<HubSkillVersionFullDto>(
    `/api/skill-hub/skills/${encodeURIComponent(skillId)}/versions/${encodeURIComponent(version)}`,
    '加载版本全文',
    'object',
  );
}

export async function getHubSkillLineage(skillId: string): Promise<EvoMapDto> {
  return hubRequest<EvoMapDto>(
    `/api/skill-hub/skills/${encodeURIComponent(skillId)}/lineage`,
    '加载进化血缘',
    'object',
  );
}

export async function getHubLineage(skillIds?: string[]): Promise<EvoMapDto> {
  return hubRequest<EvoMapDto>('/api/skill-hub/lineage', '加载 EVO MAP', 'object', {
    params: skillIds && skillIds.length > 0 ? { skillIds: skillIds.join(',') } : undefined,
  });
}

export async function updateHubSkillMeta(
  skillId: string,
  req: UpdateHubSkillMetaRequest,
): Promise<HubSkillSummaryDto> {
  return hubRequest<HubSkillSummaryDto>(
    `/api/skill-hub/skills/${encodeURIComponent(skillId)}`,
    '更新技能元数据',
    'object',
    { method: 'PATCH', data: req },
  );
}

export async function retireHubSkill(skillId: string): Promise<void> {
  return request(`/api/skill-hub/skills/${encodeURIComponent(skillId)}`, { method: 'DELETE' });
}

export async function listHubInstalls(
  params?: ListHubInstallsParams,
): Promise<HubSkillInstallDto[]> {
  return hubRequest<HubSkillInstallDto[]>('/api/skill-hub/installs', '加载安装台账', 'array', {
    params,
  });
}

export async function listHubEvents(params?: ListHubEventsParams): Promise<HubSkillEventDto[]> {
  return hubRequest<HubSkillEventDto[]>('/api/skill-hub/events', '加载审计事件', 'array', {
    params,
  });
}

// ── 写路径（2026-09-21 追加）────────────────────────────────────
// 契约来源：SkillHubController.cs 实际路由（类级 [Route("api/skill-hub")]）
//   POST /api/skill-hub/skills                      → PublishHubSkillRequest
//   POST /api/skill-hub/skills/{skillId}/versions   → PublishHubSkillRequest（服务端以路由 skillId 为准）
//   POST /api/skill-hub/installs                    → RegisterInstallRequest
//   GET  /api/skill-hub/updates?agentInstanceId=    → ListUpdatesAsync(agentInstanceId)
// 既有 hubRequest 的 method 联合类型只覆盖 'GET' | 'PATCH' | 'DELETE'（冻结签名，不做改动），
// 因此这里追加 hubWriteRequest：POST 端点复用同一套「路径 + HTTP 状态码 + 形状断言」错误文案，
// 保证写失败时也能直接读出是哪个端点在报错。

/** 发布新技能请求体（对齐 C# PuddingCode.Skills.PublishHubSkillRequest）。 */
export interface PublishHubSkillRequest {
  skillId: string;
  name: string;
  summary?: string | null;
  description?: string | null;
  tags?: string[] | null;
  keywords?: string[] | null;
  version: string;
  skillMarkdown: string;
  manifestJson?: string | null;
  evolutionAction?: string | null;
  parentVersion?: string | null;
  relatedSkillIds?: string[] | null;
  publishedByAgentId?: string | null;
  publishedByWorkspaceId?: string | null;
  publishNote?: string | null;
  evidenceJson?: string | null;
  visibility?: string;
}

/**
 * 发布新版本请求体：后端复用 PublishHubSkillRequest（SkillId 取路由，Name 不参与校验），
 * 前端只声明该端点实际读取的字段，避免调用方被迫填写服务端忽略的 name。
 */
export interface PublishHubSkillVersionRequest {
  version: string;
  skillMarkdown: string;
  evolutionAction?: string | null;
  parentVersion?: string | null;
  relatedSkillIds?: string[] | null;
  publishedByAgentId?: string | null;
  publishedByWorkspaceId?: string | null;
  publishNote?: string | null;
  evidenceJson?: string | null;
}

/** 登记安装请求体（对齐 C# PuddingCode.Skills.RegisterInstallRequest；按 skillId + agentInstanceId upsert）。 */
export interface RegisterHubInstallRequest {
  skillId: string;
  agentInstanceId: string;
  workspaceId?: string | null;
  installedVersion: string;
  contentHash?: string | null;
  installedBy?: string | null;
}

/** 写端点统一入口：文案风格与 hubRequest 完全一致，额外允许 POST。 */
async function hubWriteRequest<T>(path: string, label: string, data: unknown): Promise<T> {
  let payload: unknown;
  try {
    payload = await request(path, { method: 'POST', data });
  } catch (err) {
    throw new Error(`${label}（${path}）：请求失败 —— ${describeHttpError(err)}。${SHAPE_HINT}`);
  }

  if (payload === null || typeof payload !== 'object' || Array.isArray(payload)) {
    throw new Error(
      `${label}（${path}）：服务端返回的不是对象，实际为 ${describeShape(payload)}。${SHAPE_HINT}`,
    );
  }
  return payload as T;
}

/** POST /api/skill-hub/skills — 发布新技能（SkillId 已存在 → 409）。 */
export async function publishHubSkill(req: PublishHubSkillRequest): Promise<HubSkillSummaryDto> {
  return hubWriteRequest<HubSkillSummaryDto>('/api/skill-hub/skills', '发布技能', req);
}

/** POST /api/skill-hub/skills/{skillId}/versions — 发布新版本 / 进化（版本号已存在 → 409）。 */
export async function publishHubSkillVersion(
  skillId: string,
  req: PublishHubSkillVersionRequest,
): Promise<HubSkillVersionDto> {
  return hubWriteRequest<HubSkillVersionDto>(
    `/api/skill-hub/skills/${encodeURIComponent(skillId)}/versions`,
    '发布技能新版本',
    req,
  );
}

/** POST /api/skill-hub/installs — 登记安装台账。 */
export async function registerHubInstall(
  req: RegisterHubInstallRequest,
): Promise<HubSkillInstallDto> {
  return hubWriteRequest<HubSkillInstallDto>('/api/skill-hub/installs', '登记安装', req);
}

/** GET /api/skill-hub/updates?agentInstanceId= — 指定 Agent 实例的待更新清单（本地版本落后于最新版本）。 */
export async function listHubUpdates(agentInstanceId: string): Promise<HubSkillUpdateDto[]> {
  return hubRequest<HubSkillUpdateDto[]>('/api/skill-hub/updates', '加载待更新清单', 'array', {
    params: { agentInstanceId },
  });
}
