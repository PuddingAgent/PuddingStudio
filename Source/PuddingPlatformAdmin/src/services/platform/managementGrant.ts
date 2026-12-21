import type { WorkspaceAgentDto } from './api';

export const MANAGEMENT_CAPABILITY_ID = 'cap-manage-agents';

export const isManagementCapability = (id: string) =>
  [MANAGEMENT_CAPABILITY_ID, 'cap-manage-tasks'].includes(id.trim().toLowerCase());

export const hasManagementGrant = (agent: Pick<WorkspaceAgentDto, 'selectedCapabilityIds'>) =>
  agent.selectedCapabilityIds?.some((id) => id.toLowerCase() === MANAGEMENT_CAPABILITY_ID) ?? false;
