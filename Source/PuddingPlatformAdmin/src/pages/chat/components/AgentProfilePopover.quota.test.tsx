import { fireEvent, render, screen, waitFor } from '@testing-library/react';
import * as React from 'react';
import { getCliQuota } from '@/services/platform/api';
import { resetCliQuotaStoreForTest } from '../hooks/useCliQuota';
import AgentProfilePopover from './AgentProfilePopover';

type CliQuotaDto = import('@/services/platform/api').CliQuotaDto;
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

const mockedGetCliQuota = getCliQuota as jest.Mock;

function sampleQuotaDto(overrides: Partial<CliQuotaDto> = {}): CliQuotaDto {
  return {
    tool: 'agy',
    driver: 'antigravity',
    isAvailable: true,
    groups: [
      {
        groupName: 'Gemini Models',
        limits: [
          {
            window: 'Weekly Limit Remaining',
            windowKind: 'weekly',
            remainingPercent: 11,
            isDisabled: false,
            resetAtUtc: '2026-12-21T06:03:56Z',
          },
          {
            window: 'Five Hour Limit Remaining',
            windowKind: 'five_hour',
            remainingPercent: 22,
            isDisabled: false,
            resetAtUtc: '2026-12-19T06:50:33Z',
          },
        ],
      },
      {
        groupName: 'Claude and GPT models',
        limits: [
          {
            window: 'Weekly Limit Remaining',
            windowKind: 'weekly',
            remainingPercent: 0,
            isDisabled: false,
            resetAtUtc: '2026-12-24T13:47:59Z',
          },
          {
            window: 'Five Hour Limit Remaining',
            windowKind: 'five_hour',
            remainingPercent: null,
            isDisabled: true,
            resetAtUtc: null,
          },
        ],
      },
    ],
    queriedAtUtc: '2026-12-19T05:00:00Z',
    cacheExpiresAtUtc: '2026-12-19T05:03:00Z',
    fromCache: false,
    error: null,
    errorCode: null,
    ...overrides,
  };
}

function makeAgyAgent(overrides: Partial<WorkspaceAgentDto> = {}): WorkspaceAgentDto {
  return {
    agentId: 'agy-1',
    name: '反重力助手',
    displayName: '反重力助手',
    isEnabled: true,
    isFrozen: false,
    createdAt: '2026-12-19T00:00:00Z',
    updatedAt: '2026-12-19T00:00:00Z',
    cliDriver: 'antigravity',
    cliInstallationId: 'inst-agy',
    ...overrides,
  };
}

describe('AgentProfilePopover 额度区块', () => {
  beforeEach(() => {
    jest.clearAllMocks();
    resetCliQuotaStoreForTest();
  });

  test('展示 Gemini Models 与 Claude and GPT models 两组额度、重置时间与 disabled 状态，并支持手动刷新', async () => {
    const initial = sampleQuotaDto();
    const onAgentUpdated = jest.fn();
    const agent = makeAgyAgent({
      quota: {
        kind: 'cli_quota',
        source: 'agy',
        isAvailable: true,
        queriedAtUtc: initial.queriedAtUtc,
        groups: initial.groups,
      },
    });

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

    const quotaSection = await screen.findByTestId('agent-profile-quota');
    expect(quotaSection.textContent).toContain('额度');
    expect(quotaSection.textContent).toContain('Gemini Models');
    expect(quotaSection.textContent).toContain('Claude and GPT models');
    expect(quotaSection.textContent).toContain('11%');
    expect(quotaSection.textContent).toContain('22%');
    expect(quotaSection.textContent).toContain('0%');
    expect(quotaSection.textContent).toContain('已停用');
    expect(quotaSection.textContent).toContain('重置');
    // 已有 agent list 缓存时不重复请求
    expect(mockedGetCliQuota).not.toHaveBeenCalled();

    // 点击刷新按钮触发强制刷新（refresh=true）并更新显示与回传 onAgentUpdated
    const refreshed = sampleQuotaDto({
      groups: [
        {
          groupName: 'Gemini Models',
          limits: [
            {
              window: 'Weekly Limit Remaining',
              windowKind: 'weekly',
              remainingPercent: 8,
              isDisabled: false,
              resetAtUtc: '2026-12-21T06:03:56Z',
            },
            {
              window: 'Five Hour Limit Remaining',
              windowKind: 'five_hour',
              remainingPercent: 18,
              isDisabled: false,
              resetAtUtc: '2026-12-19T06:50:33Z',
            },
          ],
        },
        initial.groups[1],
      ],
    });
    mockedGetCliQuota.mockResolvedValueOnce(refreshed);

    fireEvent.click(screen.getByRole('button', { name: '刷新额度' }));

    await waitFor(() => {
      expect(mockedGetCliQuota).toHaveBeenCalledWith('agy', true);
      expect(screen.getByTestId('agent-profile-quota').textContent).toContain('8%');
      expect(screen.getByTestId('agent-profile-quota').textContent).toContain('18%');
    });
    expect(onAgentUpdated).toHaveBeenCalledWith(
      expect.objectContaining({
        agentId: 'agy-1',
        quota: expect.objectContaining({
          kind: 'cli_quota',
          source: 'agy',
          isAvailable: true,
        }),
      }),
    );
  });

  test('无数据或查询失败时显示「—」绝不伪造 0%', async () => {
    mockedGetCliQuota.mockResolvedValueOnce(
      sampleQuotaDto({
        isAvailable: false,
        groups: [],
        error: 'agy usage 超时',
        errorCode: 'timeout',
      }),
    );

    render(
      <AgentProfilePopover
        workspaceId="default"
        agent={makeAgyAgent({ quota: null })}
        statusLabel="空闲"
        statusTone="idle"
        open
        onChat={jest.fn()}
        onEdit={jest.fn()}
      >
        <span>触发器</span>
      </AgentProfilePopover>,
    );

    await waitFor(() => {
      expect(mockedGetCliQuota).toHaveBeenCalledWith('agy', false);
      expect(screen.getByTestId('agent-profile-quota').textContent).toContain(
        'agy usage 超时',
      );
    });

    const text = screen.getByTestId('agent-profile-quota').textContent ?? '';
    expect(text).toContain('Gemini Models');
    expect(text).toContain('Claude and GPT models');
    expect(text).toContain('—');
    expect(text).not.toContain('0%');
  });

  test('非 agy 智能体不显示 CLI 额度区块也不触发查询', () => {
    render(
      <AgentProfilePopover
        workspaceId="default"
        agent={makeAgyAgent({ cliDriver: 'codex', cliInstallationId: 'inst-codex' })}
        statusLabel="空闲"
        statusTone="idle"
        open
        onChat={jest.fn()}
        onEdit={jest.fn()}
      >
        <span>触发器</span>
      </AgentProfilePopover>,
    );

    expect(screen.queryByTestId('agent-profile-quota')).toBeNull();
    expect(mockedGetCliQuota).not.toHaveBeenCalled();
  });
});
