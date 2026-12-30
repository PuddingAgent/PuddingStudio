import { request } from '@umijs/max';
import type {
  AddWorkspaceMemberRequest,
  CreateWorkspaceRequest,
  UpdateWorkspaceRequest,
  WorkspaceMemberDto,
  WorkspaceWithPermDto,
} from './workspaces';

export type TeamMemberRole = 'Member' | 'Admin';

export interface TeamDto {
  id: number;
  teamId: string;
  name: string;
  description?: string;
  isEnabled: boolean;
  memberCount: number;
  workspaceCount: number;
  createdAt: string;
}

export interface TeamDetailDto extends TeamDto {
  members: TeamMemberDto[];
  workspaces: WorkspaceWithPermDto[];
}

export interface UpsertTeamRequest {
  teamId: string;
  name: string;
  description?: string;
  isEnabled: boolean;
}

export interface TeamMemberDto {
  userId: string;
  username: string;
  displayName?: string;
  role: TeamMemberRole;
}

export interface AddTeamMemberRequest {
  userId: string;
  role: TeamMemberRole;
}

// ─── Team API ────────────────────────────────────────────────────

export async function listTeams(): Promise<TeamDto[]> {
  return request('/api/teams', { method: 'GET' });
}

export async function getTeam(teamId: string): Promise<TeamDetailDto> {
  return request(`/api/teams/${encodeURIComponent(teamId)}`, { method: 'GET' });
}

export async function createTeam(req: UpsertTeamRequest): Promise<TeamDto> {
  return request('/api/teams', { method: 'POST', data: req });
}

export async function updateTeam(teamId: string, req: UpsertTeamRequest): Promise<TeamDto> {
  return request(`/api/teams/${encodeURIComponent(teamId)}`, { method: 'PUT', data: req });
}

export async function deleteTeam(teamId: string): Promise<void> {
  return request(`/api/teams/${encodeURIComponent(teamId)}`, { method: 'DELETE' });
}

export async function addTeamMember(teamId: string, req: AddTeamMemberRequest): Promise<TeamMemberDto> {
  return request(`/api/teams/${encodeURIComponent(teamId)}/members`, { method: 'POST', data: req });
}

export async function removeTeamMember(teamId: string, userId: string): Promise<void> {
  return request(
    `/api/teams/${encodeURIComponent(teamId)}/members/${encodeURIComponent(userId)}`,
    { method: 'DELETE' },
  );
}

// ─── Workspace (under teams) API ─────────────────────────────────

export async function listTeamWorkspaces(teamId: string): Promise<WorkspaceWithPermDto[]> {
  return request(`/api/teams/${encodeURIComponent(teamId)}/workspaces`, { method: 'GET' });
}

export async function createTeamWorkspace(
  teamId: string, req: CreateWorkspaceRequest,
): Promise<WorkspaceWithPermDto> {
  return request(`/api/teams/${encodeURIComponent(teamId)}/workspaces`, {
    method: 'POST', data: req,
  });
}

export async function getWorkspaceBySlug(workspaceId: string): Promise<WorkspaceWithPermDto> {
  return request(`/api/teams/workspaces/${encodeURIComponent(workspaceId)}`, { method: 'GET' });
}

export async function updateWorkspacePerm(
  workspaceId: string, req: UpdateWorkspaceRequest,
): Promise<WorkspaceWithPermDto> {
  return request(`/api/teams/workspaces/${encodeURIComponent(workspaceId)}`, {
    method: 'PUT', data: req,
  });
}

export async function deleteWorkspacePerm(workspaceId: string): Promise<void> {
  return request(`/api/teams/workspaces/${encodeURIComponent(workspaceId)}`, { method: 'DELETE' });
}

export async function listWorkspaceMembers(workspaceId: string): Promise<WorkspaceMemberDto[]> {
  return request(`/api/teams/workspaces/${encodeURIComponent(workspaceId)}/members`, {
    method: 'GET',
  });
}

export async function addWorkspaceMember(
  workspaceId: string, req: AddWorkspaceMemberRequest,
): Promise<WorkspaceMemberDto> {
  return request(`/api/teams/workspaces/${encodeURIComponent(workspaceId)}/members`, {
    method: 'POST', data: req,
  });
}

export async function removeWorkspaceMember(workspaceId: string, id: number): Promise<void> {
  return request(`/api/teams/workspaces/${encodeURIComponent(workspaceId)}/members/${id}`, {
    method: 'DELETE',
  });
}
