import { fireEvent, render, screen } from '@testing-library/react';
import * as React from 'react';
import type { CapabilityDto } from '@/services/platform/api';
import AgentQuickPermissionsSection, {
  classifyCapabilityGroup,
  computeGroupCheckStates,
  getDefaultCoreCapabilityIds,
  toggleCapabilityGroup,
} from './AgentQuickPermissionsSection';

function cap(
  id: string,
  flags: Partial<Pick<CapabilityDto, 'requiresFileWrite' | 'requiresNetworkAccess' | 'requiresShellExecution' | 'isEnabled'>> = {},
): CapabilityDto {
  return {
    id: 1,
    capabilityId: id,
    sourceKind: 'builtin',
    runtimeStatus: 'available',
    name: id,
    toolName: id,
    requiresFileWrite: Boolean(flags.requiresFileWrite),
    requiresNetworkAccess: Boolean(flags.requiresNetworkAccess),
    requiresShellExecution: Boolean(flags.requiresShellExecution),
    isEnabled: flags.isEnabled ?? true,
    sortOrder: 0,
    createdAt: '',
    updatedAt: '',
  };
}

const sampleCaps: CapabilityDto[] = [
  cap('cap-file-read'),
  cap('cap-search-grep'),
  cap('cap-file-write', { requiresFileWrite: true }),
  cap('cap-file-patch', { requiresFileWrite: true }),
  cap('cap-web-search', { requiresNetworkAccess: true }),
  cap('cap-shell-exec', { requiresShellExecution: true }),
];

test('默认核心工具集包含基础只读、文件写入与网络访问，不包含命令执行', () => {
  expect(classifyCapabilityGroup(sampleCaps[0])).toBe('readOnly');
  expect(classifyCapabilityGroup(sampleCaps[2])).toBe('fileWrite');
  expect(classifyCapabilityGroup(sampleCaps[4])).toBe('network');
  expect(classifyCapabilityGroup(sampleCaps[5])).toBe('shell');

  expect(getDefaultCoreCapabilityIds(sampleCaps)).toEqual([
    'cap-file-read',
    'cap-search-grep',
    'cap-file-write',
    'cap-file-patch',
    'cap-web-search',
  ]);
});

test('部分勾选的分组显示 partial 状态，且切换其他分组时原样保留', () => {
  const initial = ['cap-file-read', 'cap-file-write'];
  expect(computeGroupCheckStates(sampleCaps, initial)).toEqual({
    readOnly: 'partial',
    fileWrite: 'partial',
    network: 'none',
    shell: 'none',
  });

  const next = toggleCapabilityGroup(sampleCaps, initial, 'network', true);
  expect(next).toEqual(['cap-file-read', 'cap-file-write', 'cap-web-search']);
});

test('内置智能体渲染分组开关、部分开启提示和后台精细配置链接', () => {
  const onChange = jest.fn();
  const onMode = jest.fn();
  render(
    <AgentQuickPermissionsSection
      kind="builtin"
      permissionMode="auto"
      onPermissionModeChange={onMode}
      capabilities={sampleCaps}
      selectedCapabilityIds={['cap-file-read', 'cap-file-write', 'cap-file-patch']}
      onSelectedCapabilityIdsChange={onChange}
      workspaceId="ws-1"
      showAdminLink
    />,
  );

  expect(screen.getByText('部分开启')).toBeTruthy();
  expect(screen.getByRole('link', { name: /去后台精细配置/ }).getAttribute('href')).toBe(
    '/admin/workspaces/ws-1',
  );

  fireEvent.click(screen.getByText('完全访问'));
  expect(onMode).toHaveBeenCalledWith('full');

  fireEvent.click(screen.getByLabelText(/命令执行/));
  expect(onChange).toHaveBeenCalledWith([
    'cap-file-read',
    'cap-file-write',
    'cap-file-patch',
    'cap-shell-exec',
  ]);
});

test('同伴委派可分别选择只读、仅文字或原生工具', () => {
  const onToggle = jest.fn();
  render(
    <AgentQuickPermissionsSection
      kind="cli"
      permissionMode="auto"
      onPermissionModeChange={jest.fn()}
      delegationMode="read"
      onDelegationModeChange={onToggle}
    />,
  );
  fireEvent.click(screen.getByText('原生工具'));
  expect(onToggle).toHaveBeenCalledWith('native');
  fireEvent.click(screen.getByText('仅文字'));
  expect(onToggle).toHaveBeenCalledWith('text');
});

test('管理权限不属于默认能力，切换基础只读不会增删管理权限', () => {
  const management = ['CAP-MANAGE-AGENTS', 'cap-manage-tasks'];
  const caps = [cap('read'), ...management.map((id) => cap(id))];
  expect(getDefaultCoreCapabilityIds(caps)).toEqual(['read']);
  expect(toggleCapabilityGroup(caps, [], 'readOnly', true)).toEqual(['read']);
  expect(toggleCapabilityGroup(caps, ['read', ...management], 'readOnly', false)).toEqual(management);
});

test.each(['builtin', 'cli'] as const)('%s 单独切换管理权限', (kind) => {
  const change = jest.fn();
  const select = jest.fn();
  render(
    <AgentQuickPermissionsSection
      kind={kind}
      permissionMode="auto"
      onPermissionModeChange={jest.fn()}
      managementGrant
      canToggleManagementGrant
      onManagementGrantChange={change}
      onSelectedCapabilityIdsChange={select}
    />,
  );
  expect(screen.getByText(/关闭后仍可与同伴协作、管理任务/)).toBeTruthy();
  fireEvent.click(screen.getByRole('switch', { name: '管理权限' }));
  expect(change).toHaveBeenCalledWith(false);
  expect(select).not.toHaveBeenCalled();
});
