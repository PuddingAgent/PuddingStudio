import { worktreeName } from '@/components/git/worktreeName';
import React from 'react';
import { Button, Popover, Space, Tag, Typography } from 'antd';
import type { TaskDto, TaskOwnerProfile } from '../../workspace-tasks/types';

export const hasTaskOwner = (task: TaskDto) => Boolean(
  task.activeAssignmentId || task.ownerChat || task.ownerProfile ||
  task.preferredAgentId?.startsWith('crew.') || task.executionView?.lastExecution?.agentId?.startsWith('crew.'),
);

function ProfileDetails({ profile }: { profile: TaskOwnerProfile }) {
  const temporary = profile.lifecycle === 'TaskBound';
  return (
    <div style={{ width: 'min(320px, 75vw)', overflowWrap: 'anywhere' }}>
      <strong>{profile.displayName}</strong>
      <p style={{ margin: '4px 0 10px' }}>
        {temporary ? '临时负责人随本单创建和回收，资料只读。' : '这位负责人是工作区的常驻智能体。'}
      </p>
      <div>来源 · {profile.sourceTemplateName || profile.sourceTemplateId || '通用助手'}</div>
      {profile.sourceTemplateDescription && (
        <Typography.Paragraph ellipsis={{ rows: 3, expandable: true, symbol: '展开' }}>
          {profile.sourceTemplateDescription}
        </Typography.Paragraph>
      )}
      {!!profile.capabilities.length && (
        <Space size={[4, 4]} wrap style={{ margin: '8px 0' }}>
          {profile.capabilities.map(label => <Tag key={label}>{label}</Tag>)}
        </Space>
      )}
      <div style={{ marginTop: 6 }}>智能体编号</div>
      <Typography.Text code copyable={{ text: profile.agentId, tooltips: ['复制编号', '已复制'] }}>
        {profile.agentId}
      </Typography.Text>
    </div>
  );
}

export function TaskOwnerCard({ task, busy, reload, execution, delivery }: {
  task: TaskDto;
  busy: boolean;
  reload: () => void;
  execution: () => void;
  delivery: () => void;
}) {
  const profile = task.ownerProfile;
  const ownerId = profile?.agentId || task.ownerChat?.agentId;
  const view = task.executionView;
  const last = view?.lastExecution;
  const info = view?.activeExecutions.find(item => item.agentId === ownerId)
    ?? (last?.agentId === ownerId ? last : undefined);
  const branch = info?.branch || task.branch;
  const worktree = info?.worktree || task.worktree;
  const model = [profile?.providerId, profile?.modelId].filter(Boolean).join(' / ');
  const label = profile?.lifecycle === 'Resident' ? profile.displayName : profile?.sourceTemplateName || '通用助手';
  const tagStyle = { whiteSpace: 'normal', overflowWrap: 'anywhere', maxWidth: '100%', margin: 0 } as const;
  return (
    <section aria-label="负责人资料" style={{
      display: 'flex', alignItems: 'center', justifyContent: 'space-between', flexWrap: 'wrap',
      gap: 10, padding: '10px 14px', borderRadius: 8, minWidth: 0,
      border: '1px solid var(--pudding-chat-border)', background: 'var(--pudding-chat-surface)',
    }}>
      <div style={{ display: 'flex', alignItems: 'center', flexWrap: 'wrap', minWidth: 0, gap: 6 }}>
        <strong style={{ fontSize: 14, overflowWrap: 'anywhere' }}>
          {profile ? `任务负责人 · ${label}` : '任务负责人'}
        </strong>
        {profile?.lifecycle === 'TaskBound' && (
          <Tag color={profile.isReclaimed ? 'default' : profile.isFrozen ? 'orange' : 'green'} style={tagStyle}>
            {profile.isReclaimed ? '已回收' : profile.isFrozen ? '冻结' : '活跃'}
          </Tag>
        )}
        {model && <Tag style={tagStyle}>{model}</Tag>}
        {branch && <Tag style={tagStyle}>分支 · {branch}</Tag>}
        {worktree && <Tag style={tagStyle}>工作树 · {worktreeName(worktree)}</Tag>}
        {profile ? (
          <Popover trigger="click" placement="bottomLeft" content={<ProfileDetails profile={profile} />}>
            <Button type="link" size="small">查看详情</Button>
          </Popover>
        ) : (
          <span>{busy ? '正在读取资料…' : '暂时无法读取负责人资料，请刷新重试。'}</span>
        )}
      </div>
      <Space wrap size={6}>
        <Button size="small" onClick={execution}>执行记录</Button>
        <Button size="small" onClick={delivery}>交付物</Button>
        <Button size="small" onClick={reload} loading={busy}>刷新状态</Button>
      </Space>
    </section>
  );
}
