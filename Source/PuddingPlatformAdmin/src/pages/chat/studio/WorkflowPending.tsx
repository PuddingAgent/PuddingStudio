import { LayoutOutlined } from '@ant-design/icons';
import { Badge, Button, Dropdown } from 'antd';
import React from 'react';
import type { Studio } from './StudioContext';

export function PendingMenu({
  studio,
  items,
  children,
  placement,
}: {
  studio: Studio;
  items: Studio['pending'];
  children: React.ReactElement;
  placement: 'topRight' | 'bottomRight';
}) {
  return (
    <Dropdown
      trigger={['click']}
      placement={placement}
      menu={{
        items: items.map(({ key, label, nodeId, runId }) => ({
          key,
          label: <span className="ps-pending-label">{label}</span>,
          onClick: () => studio.open('graph', undefined, nodeId, runId),
        })),
        style: { maxHeight: '45vh', overflowY: 'auto' },
      }}
    >
      {children}
    </Dropdown>
  );
}

export function TaskDetailsButton({ studio }: { studio: Studio }) {
  const { active, pending } = studio;
  const first = pending[0];
  const label = first ? `任务详情，${pending.length} 项待办` : '任务详情';
  const button = (
    <Button
      className="ps-detail"
      type="text"
      icon={
        <Badge dot={!!first} color="#ed8b16">
          <LayoutOutlined />
        </Badge>
      }
      aria-label={label}
      title={label}
      onClick={() => {
        if (pending.length > 1) return;
        if (first) studio.open('graph', undefined, first.nodeId, first.runId);
        else if (active)
          studio.open('graph', undefined, undefined, active.runId);
        else studio.open('tasks');
      }}
    >
      <span className="ps-label">任务详情</span>
    </Button>
  );
  return pending.length > 1 ? (
    <PendingMenu studio={studio} items={pending} placement="bottomRight">
      {button}
    </PendingMenu>
  ) : (
    button
  );
}
