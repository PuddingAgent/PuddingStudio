import { request } from '@umijs/max';

// ─── User & Org Types ────────────────────────────────────────────

export type UserType = 'Admin' | 'SimpleUser';

export interface AppUserDto {
  id: number;
  userId: string;
  username: string;
  email: string;
  displayName?: string;
  userType: UserType;
  isEnabled: boolean;
  roleIds: string[];
  createdAt: string;
  avatar?: string;
}

export interface CreateUserRequest {
  userId: string;
  username: string;
  email: string;
  password: string;
  displayName?: string;
  userType: UserType;
}

export interface UpdateUserRequest {
  username: string;
  email: string;
  displayName?: string;
  userType: UserType;
  isEnabled: boolean;
}

export interface AppRoleDto {
  id: number;
  roleId: string;
  name: string;
  description?: string;
  permissions: string[];
  isSystemRole: boolean;
  createdAt: string;
}

export interface UpsertRoleRequest {
  roleId: string;
  name: string;
  description?: string;
  permissions: string[];
}

// ─── FileSystem 目录浏览 / 校验（Admin 专用，与 FileSystemBrowseApiController 对齐）───

export interface DirectoryEntryDto {
  name: string;
  fullPath: string;
  isGitRepo: boolean;
  hasChildren: boolean;
}

export interface DirectoryShortcutDto {
  name: string;
  fullPath: string;
  /** 'drive' | 'shortcut' */
  kind: string;
}

export interface BrowseDirectoriesResponse {
  currentPath?: string | null;
  parentPath?: string | null;
  shortcuts: DirectoryShortcutDto[];
  directories: DirectoryEntryDto[];
}

export interface ValidateDirectoryRequest {
  path?: string | null;
  createDirectoryIfMissing?: boolean;
  /** 编辑工作区时排除自身，避免把自己算作「已被占用」 */
  excludeWorkspaceId?: string | null;
}

export interface ValidateDirectoryResponse {
  isValid: boolean;
  normalizedPath?: string | null;
  exists: boolean;
  created: boolean;
  canCreate: boolean;
  isGitRepo: boolean;
  isWritable: boolean;
  errorCode?: string | null;
  message?: string | null;
  boundWorkspaceIds: string[];
}

/** GET /api/filesystem/directories —— path 为空时仅返回盘符/快捷入口。skipErrorHandler：由调用方自行降级。 */
export async function browseDirectories(
  path?: string | null,
  options?: { signal?: AbortSignal },
): Promise<BrowseDirectoriesResponse> {
  return request('/api/filesystem/directories', {
    method: 'GET',
    params: path ? { path } : undefined,
    signal: options?.signal,
    skipErrorHandler: true,
  });
}

/** POST /api/filesystem/validate-directory —— 即时校验请勿传 createDirectoryIfMissing=true（会真的建目录）。 */
export async function validateDirectory(
  req: ValidateDirectoryRequest,
  options?: { signal?: AbortSignal },
): Promise<ValidateDirectoryResponse> {
  return request('/api/filesystem/validate-directory', {
    method: 'POST',
    data: req,
    signal: options?.signal,
    skipErrorHandler: true,
  });
}

// ─── User API ─────────────────────────────────────────────────────

export async function listUsers(): Promise<AppUserDto[]> {
  return request('/api/users', { method: 'GET' });
}

export async function getUser(userId: string): Promise<AppUserDto> {
  return request(`/api/users/${encodeURIComponent(userId)}`, { method: 'GET' });
}

export async function createUser(req: CreateUserRequest): Promise<AppUserDto> {
  return request('/api/users', { method: 'POST', data: req });
}

export async function updateUser(userId: string, req: UpdateUserRequest): Promise<AppUserDto> {
  return request(`/api/users/${encodeURIComponent(userId)}`, { method: 'PUT', data: req });
}

export async function changeUserPassword(userId: string, newPassword: string): Promise<void> {
  return request(`/api/users/${encodeURIComponent(userId)}/password`, {
    method: 'PUT', data: { newPassword },
  });
}

export async function assignUserRoles(userId: string, roleIds: string[]): Promise<AppUserDto> {
  return request(`/api/users/${encodeURIComponent(userId)}/roles`, {
    method: 'PUT', data: { roleIds },
  });
}

export async function deleteUser(userId: string): Promise<void> {
  return request(`/api/users/${encodeURIComponent(userId)}`, { method: 'DELETE' });
}

export interface UserAvatarUploadResult {
  userId?: string;
  avatar?: string;
  [key: string]: unknown;
}

/**
 * 为指定用户上传头像（multipart/form-data，字段名 file）。
 * 唯一契约地址：POST /api/users/{userId}/avatar，返回 { avatar }（新头像 URL）。
 * 上传自己需要登录；为其他用户上传需要 Admin 权限（否则 403）。
 */
export async function updateUserAvatar(
  userId: string,
  formData: FormData,
): Promise<UserAvatarUploadResult> {
  return request(`/api/users/${encodeURIComponent(userId)}/avatar`, {
    method: 'POST',
    skipErrorHandler: true, // 裁剪弹窗内提示并保留本次编辑，避免重复显示代理的错误页。
    data: formData,
    requestType: 'form',
  });
}

// ─── Role API ─────────────────────────────────────────────────────

export async function listRoles(): Promise<AppRoleDto[]> {
  return request('/api/roles', { method: 'GET' });
}

export async function createRole(req: UpsertRoleRequest): Promise<AppRoleDto> {
  return request('/api/roles', { method: 'POST', data: req });
}

export async function updateRole(roleId: string, req: UpsertRoleRequest): Promise<AppRoleDto> {
  return request(`/api/roles/${encodeURIComponent(roleId)}`, { method: 'PUT', data: req });
}

export async function deleteRole(roleId: string): Promise<void> {
  return request(`/api/roles/${encodeURIComponent(roleId)}`, { method: 'DELETE' });
}

// ─── Memory Library Admin API (ADR-030) ──────────────────────────

export async function listAgentMemoryLibraries(workspaceId: string, agentId: string): Promise<
  { libraryId: string; workspaceId: string; agentId?: string; name: string; description?: string; createdAt: number; updatedAt: number }[]
> {
  return request(`/api/admin/memory-library/workspaces/${encodeURIComponent(workspaceId)}/agents/${encodeURIComponent(agentId)}/libraries`);
}

export async function ensureAgentDefaultMemoryLibrary(workspaceId: string, agentId: string): Promise<
  { libraryId: string; workspaceId: string; agentId?: string; name: string; description?: string; createdAt: number; updatedAt: number }
> {
  return request(`/api/admin/memory-library/workspaces/${encodeURIComponent(workspaceId)}/agents/${encodeURIComponent(agentId)}/libraries/default`, {
    method: 'POST',
  });
}

export async function getAgentMemoryLibraryTree(
  workspaceId: string,
  agentId: string,
  libraryId: string,
): Promise<
  { id: string; parentId: string | null; type: string; title: string; summary?: string; status: string; bookId?: string; children: any[] }[]
> {
  return request(`/api/admin/memory-library/workspaces/${encodeURIComponent(workspaceId)}/agents/${encodeURIComponent(agentId)}/libraries/${encodeURIComponent(libraryId)}/tree`);
}

export async function getAgentMemoryBookPage(
  workspaceId: string,
  agentId: string,
  bookId: string,
): Promise<{
  workspaceId: string;
  libraryId: string;
  bookId: string;
  title: string;
  summary?: string;
  status: string;
  chapters: { chapterId: string; bookId: string; title: string; content: string; contentType: string; importance: number; createdAt: number; updatedAt: number }[];
}> {
  return request(`/api/admin/memory-library/workspaces/${encodeURIComponent(workspaceId)}/agents/${encodeURIComponent(agentId)}/books/${encodeURIComponent(bookId)}`);
}

export async function searchAgentMemoryLibrary(
  workspaceId: string,
  agentId: string,
  query: string,
  topK = 20,
): Promise<
  { bookId: string; chapterId: string; bookTitle: string; snippet: string; score: number }[]
> {
  return request(`/api/admin/memory-library/workspaces/${encodeURIComponent(workspaceId)}/agents/${encodeURIComponent(agentId)}/search`, {
    params: { query, topK },
  });
}

// ─── Memory Library Write API ──────────────────────────────────

export async function createAgentMemoryTreeNode(workspaceId: string, agentId: string, req: {
  libraryId: string;
  parentNodeId?: string;
  name: string;
  summary?: string;
  nodeType: string;
}): Promise<any> {
  return request(`/api/admin/memory-library/workspaces/${encodeURIComponent(workspaceId)}/agents/${encodeURIComponent(agentId)}/tree-nodes`, {
    method: 'POST',
    data: { ...req, workspaceId },
  });
}

export async function createAgentMemoryBook(workspaceId: string, agentId: string, req: {
  libraryId: string;
  nodeId?: string;
  title: string;
  summary?: string;
}): Promise<any> {
  return request(`/api/admin/memory-library/workspaces/${encodeURIComponent(workspaceId)}/agents/${encodeURIComponent(agentId)}/books`, {
    method: 'POST',
    data: { ...req, workspaceId },
  });
}

export async function updateAgentMemoryBook(
  workspaceId: string,
  agentId: string,
  bookId: string,
  req: { title: string; summary?: string },
): Promise<any> {
  return request(`/api/admin/memory-library/workspaces/${encodeURIComponent(workspaceId)}/agents/${encodeURIComponent(agentId)}/books/${encodeURIComponent(bookId)}`, {
    method: 'PUT', data: req,
  });
}

export async function createAgentMemoryChapter(workspaceId: string, agentId: string, req: {
  bookId: string;
  title: string;
  content: string;
  importance: number;
}): Promise<any> {
  return request(`/api/admin/memory-library/workspaces/${encodeURIComponent(workspaceId)}/agents/${encodeURIComponent(agentId)}/chapters`, {
    method: 'POST', data: req,
  });
}

export async function updateAgentMemoryChapter(
  workspaceId: string,
  agentId: string,
  chapterId: string,
  req: { title: string; content: string; importance: number },
): Promise<any> {
  return request(`/api/admin/memory-library/workspaces/${encodeURIComponent(workspaceId)}/agents/${encodeURIComponent(agentId)}/chapters/${encodeURIComponent(chapterId)}`, {
    method: 'PUT', data: req,
  });
}

export async function archiveAgentMemoryBook(workspaceId: string, agentId: string, bookId: string): Promise<any> {
  return request(`/api/admin/memory-library/workspaces/${encodeURIComponent(workspaceId)}/agents/${encodeURIComponent(agentId)}/books/${encodeURIComponent(bookId)}/archive`, {
    method: 'POST',
  });
}

export async function archiveAgentMemoryChapter(workspaceId: string, agentId: string, chapterId: string): Promise<any> {
  return request(`/api/admin/memory-library/workspaces/${encodeURIComponent(workspaceId)}/agents/${encodeURIComponent(agentId)}/chapters/${encodeURIComponent(chapterId)}/archive`, {
    method: 'POST',
  });
}

// ─── Memory Library Sources & Pointers ──────────────────────────

export async function listAgentMemorySources(
  workspaceId: string,
  agentId: string,
  ownerType: string,
  ownerId: string,
): Promise<{ sourceReferenceId: string; ownerType: string; ownerId: string; targetType: string; targetId: string; targetRange?: string; label?: string; createdAt: number }[]> {
  return request(`/api/admin/memory-library/workspaces/${encodeURIComponent(workspaceId)}/agents/${encodeURIComponent(agentId)}/sources`, {
    params: { ownerType, ownerId },
  });
}

export async function listAgentMemoryPointers(
  workspaceId: string,
  agentId: string,
  sourceType: string,
  sourceId: string,
): Promise<{
  outgoing: { pointerId: string; targetType: string; targetId: string; targetLabel?: string; description?: string }[];
  backlinks: { pointerId: string; targetType: string; targetId: string; targetLabel?: string; description?: string }[];
}> {
  return request(`/api/admin/memory-library/workspaces/${encodeURIComponent(workspaceId)}/agents/${encodeURIComponent(agentId)}/pointers`, {
    params: { sourceType, sourceId },
  });
}
