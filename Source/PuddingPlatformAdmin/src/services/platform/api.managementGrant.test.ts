import { request } from '@umijs/max';
import { hasManagementGrant, setWorkspaceAgentManagementGrant } from './api';

jest.mock('@umijs/max', () => ({ request: jest.fn() }));

test('管理权限只发送 enabled，状态仅由智能体管理能力决定', async () => {
  await setWorkspaceAgentManagementGrant('team/a', 'a #1', false);
  expect(request).toHaveBeenCalledWith(
    '/api/workspaces/team%2Fa/agents/a%20%231/management-grant',
    expect.objectContaining({ method: 'PUT', data: { enabled: false } }),
  );
  expect(hasManagementGrant({ selectedCapabilityIds: ['cap-manage-tasks'] })).toBe(false);
  expect(hasManagementGrant({ selectedCapabilityIds: ['CAP-MANAGE-AGENTS'] })).toBe(true);
});
