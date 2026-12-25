import * as React from 'react';
import { fireEvent, render, screen, within } from '@testing-library/react';
import { App } from 'antd';
import {
  ALL_MCP_PERMISSION_GROUPS,
  MCP_PERMISSION_GROUPS,
  updateMcpBinding,
} from '@/services/platform/mcpBindingsApi';
import { McpBindingEditorPanel } from './McpBindingConfigPanel';

type ExternalAgentBindingDto = import('@/services/platform/mcpBindingsApi').ExternalAgentBindingDto;

jest.mock('@umijs/max', () => ({ request: jest.fn() }));
jest.mock('@/services/platform/mcpBindingsApi', () => ({
  ...jest.requireActual('@/services/platform/mcpBindingsApi'),
  updateMcpBinding: jest.fn(),
}));

it('已有六项权限的客户端须单独勾选智能体管理，撤销后保留原权限', async () => {
  const original: ExternalAgentBindingDto = {
    workspaceId: 'ws',
    agentId: 'mcp.editor',
    actorId: 'admin',
    displayName: '编辑器',
    enabled: true,
    allowedHubPermissions: [
      'hub.identity',
      'hub.peer_messaging',
      'hub.task.read',
      'hub.task.comment',
      'hub.task.manage',
      'hub.memory.search',
    ],
    allowedToolPacks: [],
    budgetPolicy: { messageBudget: 16, hopBudget: 2 },
    tokenActive: true,
    createdAt: '2026-12-25T00:00:00Z',
  };
  const expanded = [
    ...original.allowedHubPermissions,
    MCP_PERMISSION_GROUPS.AGENT_MANAGE,
  ];
  jest
    .mocked(updateMcpBinding)
    .mockResolvedValueOnce({ ...original, allowedHubPermissions: expanded })
    .mockResolvedValueOnce(original);
  function Editor() {
    const [binding, setBinding] = React.useState(original);
    return (
      <McpBindingEditorPanel
        binding={binding}
        workspaceId={binding.workspaceId}
        connection={null}
        onBindingChange={setBinding}
        onSecretIssued={jest.fn()}
        onSecretRevoked={jest.fn()}
        onBindingDeleted={jest.fn()}
      />
    );
  }
  render(
    <App>
      <Editor />
    </App>,
  );
  const list = within(screen.getByRole('group', { name: 'MCP 权限分组' }));
  const total = list.getAllByRole('checkbox').length;
  expect(total).toBe(ALL_MCP_PERMISSION_GROUPS.length);
  expect(screen.getByText(`已选 6 / ${total}`)).toBeTruthy();
  const toggle = (checked: boolean) =>
    list.getByRole('checkbox', { name: '智能体管理', checked });
  expect(updateMcpBinding).not.toHaveBeenCalled();
  fireEvent.click(toggle(false));
  expect(await screen.findByText(`已选 7 / ${total}`)).toBeTruthy();
  expect(updateMcpBinding).toHaveBeenNthCalledWith(1, 'ws', 'mcp.editor', {
    allowedHubPermissions: ALL_MCP_PERMISSION_GROUPS.filter((group) =>
      expanded.includes(group),
    ),
  });
  fireEvent.click(toggle(true));
  expect(await screen.findByText(`已选 6 / ${total}`)).toBeTruthy();
  expect(updateMcpBinding).toHaveBeenNthCalledWith(2, 'ws', 'mcp.editor', {
    allowedHubPermissions: original.allowedHubPermissions,
  });
  expect(toggle(false)).toBeTruthy();
});
