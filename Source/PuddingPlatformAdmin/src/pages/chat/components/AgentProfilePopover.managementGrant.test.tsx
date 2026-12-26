import { fireEvent, render, screen, waitFor } from '@testing-library/react';
import * as React from 'react';
import { setWorkspaceAgentManagementGrant, updateWorkspaceAgent } from '@/services/platform/api';
import AgentProfilePopover from './AgentProfilePopover';

jest.mock('@umijs/max', () => ({
  useModel: () => ({ initialState: { currentUser: { access: mockAccess } } }),
}));
jest.mock('@/services/platform/api', () => ({
  setWorkspaceAgentManagementGrant: jest.fn(),
  updateWorkspaceAgent: jest.fn(),
}));
jest.mock('../hooks/useChatState', () => ({ getAgentName: (a: { name: string }) => a.name }));
jest.mock('./AgentAvatarPicker', () => () => null);

let mockAccess = 'admin';
const agent = {
  agentId: 'a1', name: '助手', isEnabled: true, isFrozen: false, createdAt: '', updatedAt: '',
  selectedCapabilityIds: ['cap-manage-tasks'],
};
const onAgentUpdated = jest.fn();
const save = setWorkspaceAgentManagementGrant as jest.Mock;
const show = (canManageGrant?: boolean, value = agent) => {
  render(
    <AgentProfilePopover
      workspaceId="ws" agent={value} statusLabel="空闲" statusTone="idle" open
      canManageGrant={canManageGrant} onAgentUpdated={onAgentUpdated} onChat={jest.fn()} onEdit={jest.fn()}
    >
      <span>资料</span>
    </AgentProfilePopover>,
  );
  return screen.getByRole('switch', { name: '管理权限' }) as HTMLButtonElement;
};
beforeEach(() => { jest.clearAllMocks(); mockAccess = 'admin'; });

test('只含任务能力时开关关闭，授予仅发单字段请求', async () => {
  const updated = { ...agent, selectedCapabilityIds: ['cap-manage-agents', 'cap-manage-tasks'] };
  save.mockResolvedValueOnce(updated);
  const toggle = show();
  expect(toggle.getAttribute('aria-checked')).toBe('false');
  fireEvent.click(toggle);
  expect(toggle.disabled).toBe(true);
  await waitFor(() => expect(onAgentUpdated).toHaveBeenCalledWith(updated));
  expect(save).toHaveBeenCalledWith('ws', 'a1', true);
  expect(updateWorkspaceAgent).not.toHaveBeenCalled();
});

test('非管理员只读，管理标记不区分大小写', () => {
  mockAccess = 'user';
  const toggle = show(undefined, { ...agent, selectedCapabilityIds: ['CAP-MANAGE-AGENTS'] });
  expect(toggle.disabled).toBe(true);
  expect(toggle.getAttribute('aria-checked')).toBe('true');
  expect(screen.getByText('管理')).toBeTruthy();
  expect(screen.getByText('允许新建、调整和回收其他智能体。关闭后仍可与同伴协作、管理任务。')).toBeTruthy();
  expect(screen.getByText('仅管理员可调整')).toBeTruthy();
  fireEvent.click(toggle);
  expect(save).not.toHaveBeenCalled();
});

test('撤权失败保留原状态，可重试', async () => {
  save.mockRejectedValueOnce(new Error('offline'));
  const toggle = show(true, { ...agent, selectedCapabilityIds: ['cap-manage-agents'] });
  fireEvent.click(toggle);
  await waitFor(() => expect(toggle.disabled).toBe(false));
  expect(save).toHaveBeenCalledWith('ws', 'a1', false);
  expect(toggle.getAttribute('aria-checked')).toBe('true');
  expect(onAgentUpdated).not.toHaveBeenCalled();
  expect(updateWorkspaceAgent).not.toHaveBeenCalled();
});

test('任务临时智能体不展示管理开关', () => {
  render(
    <AgentProfilePopover
      workspaceId="ws" agent={{ ...agent, lifecycle: 'TaskBound' }} statusLabel="空闲"
      statusTone="idle" open onChat={jest.fn()} onEdit={jest.fn()}
    >
      <span>资料</span>
    </AgentProfilePopover>,
  );
  expect(screen.queryByRole('switch', { name: '管理权限' })).toBeNull();
});
