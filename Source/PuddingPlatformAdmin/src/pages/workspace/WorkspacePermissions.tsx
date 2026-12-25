import { GlobalOutlined, LockOutlined } from '@ant-design/icons';
import { Alert, Form, Select, Space, Switch, Tag, Typography } from 'antd';
import React from 'react';
import type {
  WorkspaceAccessPolicy,
  WorkspaceWithPermDto,
} from '@/services/platform/api';

export const accessOptions: { label: string; value: WorkspaceAccessPolicy }[] = [
  { label: '无访问权限', value: 'None' },
  { label: '只读', value: 'ReadOnly' },
  { label: '可读写', value: 'Write' },
  { label: '可管理', value: 'Manage' },
];

export function policyLabel(policy: WorkspaceAccessPolicy) {
  return accessOptions.find((option) => option.value === policy)?.label ?? '未设置';
}

export function CompanySharingBadge({ workspace }: { workspace: WorkspaceWithPermDto }) {
  return workspace.companySharingEnabled ? (
    <Tag color="orange" icon={<GlobalOutlined />} style={{ margin: 0 }}>
      全公司开放 · {policyLabel(workspace.companyAccessPolicy)}
    </Tag>
  ) : (
    <Tag icon={<LockOutlined />} style={{ margin: 0 }}>未向全公司开放</Tag>
  );
}

export function WorkspaceAccessSummary({ workspace }: { workspace: WorkspaceWithPermDto }) {
  return (
    <Space direction="vertical" size={4}>
      <CompanySharingBadge workspace={workspace} />
      <Typography.Text type="secondary">
        团队默认权限为{policyLabel(workspace.teamAccessPolicy)}
      </Typography.Text>
    </Space>
  );
}

export function WorkspacePermissionFields({
  canShare,
  workspace,
}: {
  canShare: boolean;
  workspace?: WorkspaceWithPermDto;
}) {
  const form = Form.useFormInstance();
  const enabled = Form.useWatch('companySharingEnabled', form);
  return (
    <>
      <Form.Item
        label="团队默认权限"
        name="teamAccessPolicy"
        extra="仅适用于所属团队成员。为账号单独设置的工作区权限优先。"
      >
        <Select options={accessOptions} />
      </Form.Item>
      {canShare ? (
        <>
          <Form.Item
            label="向全公司开放"
            name="companySharingEnabled"
            valuePropName="checked"
            extra={enabled ? undefined : '关闭时，团队外的普通账号必须单独获得授权才能进入。'}
          >
            <Switch aria-label="向全公司开放" checkedChildren="已开启" unCheckedChildren="已关闭" />
          </Form.Item>
          {enabled && (
            <>
              <Alert
                showIcon
                type="warning"
                message="全公司开放"
                description="保存后，所有已启用的账号都能按下方权限进入此工作区。单独设置的账号权限仍然优先，团队成员取团队和全公司权限中较高的一项。"
                style={{ marginBottom: 12 }}
              />
              <Form.Item name="companyAccessPolicy" label="全公司权限" rules={[{ required: true, message: '请选择开放级别' }]}>
                <Select options={accessOptions.filter((o) => o.value !== 'None')} />
              </Form.Item>
            </>
          )}
        </>
      ) : workspace ? (
        <Form.Item label="全公司共享" extra="仅系统管理员可以修改全公司的访问范围。">
          <CompanySharingBadge workspace={workspace} />
        </Form.Item>
      ) : null}
    </>
  );
}
