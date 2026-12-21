import { fireEvent, render, screen, waitFor } from '@testing-library/react';
import * as React from 'react';
import { updateWorkspaceAgent } from '@/services/platform/api';
import { resetCliQuotaStoreForTest } from '../hooks/useCliQuota';
import AgentProfilePopover from './AgentProfilePopover';

type WorkspaceAgentDto = import('@/services/platform/api').WorkspaceAgentDto;

jest.mock('@umijs/max', () => ({ useModel: () => ({ initialState: {} }) }));
jest.mock('@/services/platform/api', () => ({
  deleteWorkspaceAgentAvatar: jest.fn(),
  getCliQuota: jest.fn(),
  getWorkspaceAgent: jest.fn(),
  listAgentAvatars: jest.fn(() => Promise.resolve([])),
  listAgentCliModels: jest.fn(() => Promise.resolve({})),
  setWorkspaceAgentAvatar: jest.fn(),
  updateWorkspaceAgent: jest.fn(),
  uploadWorkspaceAgentAvatar: jest.fn(),
}));
jest.mock('../hooks/useChatState', () => ({
  getAgentName: (value: { displayName?: string; name: string }) =>
    value.displayName || value.name,
}));

const mockedUpdateWorkspaceAgent = updateWorkspaceAgent as jest.Mock;

function makeAgent(overrides: Partial<WorkspaceAgentDto> = {}): WorkspaceAgentDto {
  return {
    agentId: 'agent-1',
    name: '测试助手',
    displayName: '测试助手',
    description: '旧职责描述',
    isEnabled: true,
    isFrozen: false,
    createdAt: '2026-12-19T00:00:00Z',
    updatedAt: '2026-12-19T00:00:00Z',
    explorerModel: 'deepseek/deepseek-flash',
    plannerModel: 'deepseek/deepseek-flash',
    ...overrides,
  };
}

describe('AgentProfilePopover 职责描述行内编辑', () => {
  beforeEach(() => {
    jest.clearAllMocks();
    resetCliQuotaStoreForTest();
  });

  test('点编辑职责描述按钮 → 行内编辑 → 保存调用 updateWorkspaceAgent 并回传更新', async () => {
    const onAgentUpdated = jest.fn();
    const agent = makeAgent();
    const saved = { ...agent, description: '新的职责描述' };
    mockedUpdateWorkspaceAgent.mockResolvedValueOnce(saved);

    render(
      <AgentProfilePopover
        workspaceId="default"
        agent={agent}
        statusLabel="空闲"
        statusTone="idle"
        open
        onChat={jest.fn()}
        onEdit={jest.fn()}
        onAgentUpdated={onAgentUpdated}
      >
        <span>触发器</span>
      </AgentProfilePopover>,
    );

    expect(screen.getByText('旧职责描述')).toBeTruthy();

    fireEvent.click(screen.getByRole('button', { name: '编辑职责描述' }));
    const textarea = screen.getByLabelText('职责描述') as HTMLTextAreaElement;
    expect(textarea.value).toBe('旧职责描述');

    fireEvent.change(textarea, { target: { value: '  新的职责描述  ' } });
    fireEvent.click(screen.getByRole('button', { name: /保\s*存/ }));

    await waitFor(() => {
      expect(mockedUpdateWorkspaceAgent).toHaveBeenCalledWith(
        'default',
        'agent-1',
        expect.objectContaining({
          name: '测试助手',
          description: '新的职责描述',
          isEnabled: true,
          // PUT 整份覆盖 manifest：Smart 角色模型必须原样带回，不能被清空
          explorerModel: 'deepseek/deepseek-flash',
          plannerModel: 'deepseek/deepseek-flash',
        }),
      );
      expect(onAgentUpdated).toHaveBeenCalledWith(saved);
    });

    // 保存成功后退出编辑态
    await waitFor(() => {
      expect(screen.queryByLabelText('职责描述')).toBeNull();
    });
  });

  test('保存失败时显示错误并保留编辑态', async () => {
    const onAgentUpdated = jest.fn();
    mockedUpdateWorkspaceAgent.mockRejectedValueOnce({
      response: { data: { message: '描述过长' } },
    });

    render(
      <AgentProfilePopover
        workspaceId="default"
        agent={makeAgent()}
        statusLabel="空闲"
        statusTone="idle"
        open
        onChat={jest.fn()}
        onEdit={jest.fn()}
        onAgentUpdated={onAgentUpdated}
      >
        <span>触发器</span>
      </AgentProfilePopover>,
    );

    fireEvent.click(screen.getByRole('button', { name: '编辑职责描述' }));
    fireEvent.change(screen.getByLabelText('职责描述'), { target: { value: '新描述' } });
    fireEvent.click(screen.getByRole('button', { name: /保\s*存/ }));

    await waitFor(() => {
      expect(screen.getByRole('alert').textContent).toContain('描述过长');
    });
    expect(onAgentUpdated).not.toHaveBeenCalled();
    expect(screen.getByLabelText('职责描述')).toBeTruthy();
  });
});
