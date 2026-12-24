import React, { useState } from 'react';
import { ApiOutlined, RobotOutlined, SettingOutlined } from '@ant-design/icons';
import { Avatar, Popover, Tag } from 'antd';
import type { WorkspaceAgentDto } from '@/services/platform/api';
import {
  agentSource,
  isDefaultNeutralAvatar,
} from '@/pages/chat/components/agentSource';
import { MCP_PERMISSION_OPTIONS } from '../QuickSettings/mcpPayload';
import { CopyIdentifier } from './CopyIdentifier';
import type { Post } from './taskPosts';
import './taskIdentity.less';

const kindNames = {
  user: '用户',
  agent: '智能体',
  mcp: '外部 MCP',
  system: '系统',
  unknown: '未知身份',
};
const statusNames = {
  running: '忙碌',
  idle: '空闲',
  waiting: '等待处理',
  failed: '出现异常',
  offline: '离线',
  active: '正常',
  enabled: '已启用',
  disabled: '已停用',
  deleted: '已删除',
  unavailable: '资料不可用',
};

type Props = {
  post: Post;
  workspaceId?: string;
  agents?: WorkspaceAgentDto[];
  workingAgentIds?: string[];
  agentStatuses?: Record<
    string,
    { status: 'idle' | 'running' | 'waiting' | 'failed' | 'offline' }
  >;
};

export function TaskAuthor({
  post,
  workspaceId,
  agents,
  agentStatuses,
  workingAgentIds,
}: Props) {
  const [open, setOpen] = useState(false);
  const { author, authorId: id } = post;
  const kind =
    post.authorKind === 'agent' && id?.startsWith('mcp.')
      ? 'mcp'
      : Object.hasOwn(kindNames, post.authorKind)
        ? post.authorKind
        : 'unknown';
  const agent =
    kind === 'agent' ? agents?.find((a) => a.agentId === id) : undefined;
  const shortId = id && id.length > 16 ? id.slice(0, 10) + '…' : id;
  const name =
    kind === 'system'
      ? '系统'
      : agent?.displayName ||
        agent?.name ||
        author?.displayName ||
        author?.username ||
        shortId ||
        kindNames[kind];
  const live = agent && agentStatuses?.[agent.agentId]?.status;
  const status = agent
    ? !agent.isEnabled || agent.isFrozen
      ? 'disabled'
      : workingAgentIds?.includes(agent.agentId) &&
          live !== 'waiting' &&
          live !== 'failed'
        ? 'running'
        : live || (workingAgentIds ? 'idle' : undefined)
    : author?.status;
  const missing =
    kind === 'unknown' ||
    status === 'deleted' ||
    status === 'unavailable' ||
    (kind === 'agent' && !agent);
  const capabilities = MCP_PERMISSION_OPTIONS.filter((opt) =>
    author?.capabilities?.includes(opt.key),
  );
  const avatar = (size: number) => {
    const url = agent
      ? isDefaultNeutralAvatar(agent.avatarId, agent.avatarUrl)
        ? undefined
        : agent.avatarUrl
      : author?.avatarUrl;
    const icon =
      kind === 'mcp' ? (
        <ApiOutlined />
      ) : kind === 'system' ? (
        <SettingOutlined />
      ) : kind === 'agent' ? (
        agent?.avatarEmoji || <RobotOutlined />
      ) : (
        Array.from(name)[0]?.toUpperCase()
      );
    return (
      <Avatar
        className={'task-author-avatar task-author-' + kind}
        size={size}
        src={url || undefined}
      >
        {icon}
      </Avatar>
    );
  };
  return (
    <Popover
      trigger="click"
      destroyOnHidden
      placement="bottomLeft"
      open={open}
      onOpenChange={setOpen}
      content={
        <section aria-label="作者资料" className="task-author-card">
          <div className="task-author-heading">
            {avatar(44)}
            <div>
              <strong>{name}</strong>
              <div>
                <Tag>{kindNames[kind]}</Tag>
                {status && statusNames[status]}
              </div>
            </div>
          </div>
          {missing && <p>该身份已不存在或已停用。</p>}
          {kind === 'mcp' && !author && (
            <p>暂时无法读取客户端资料，请刷新任务详情。</p>
          )}
          <dl>
            {id && (
              <>
                <dt>ID</dt>
                <dd>
                  <CopyIdentifier id={id} />
                </dd>
              </>
            )}
            {kind === 'user' && author?.username && (
              <>
                <dt>用户名</dt>
                <dd>{author.username}</dd>
              </>
            )}
            {agent && (
              <>
                <dt>类型</dt>
                <dd>
                  {agentSource(agent.cliDriver, agent.cliInstallationId).label}
                </dd>
              </>
            )}
            {(agent?.role || author?.role) && (
              <>
                <dt>角色</dt>
                <dd>{agent?.role || author?.role}</dd>
              </>
            )}
            {kind === 'agent' && workspaceId && (
              <>
                <dt>工作区</dt>
                <dd>{workspaceId}</dd>
              </>
            )}
            {kind === 'mcp' && (
              <>
                <dt>接入方式</dt>
                <dd>本机 MCP</dd>
              </>
            )}
            {!!capabilities.length && (
              <>
                <dt>已授权</dt>
                <dd>{capabilities.map((opt) => opt.title).join('、')}</dd>
              </>
            )}
          </dl>
        </section>
      }
    >
      <button
        type="button"
        className="task-author-trigger"
        aria-expanded={open}
        aria-label={'查看 ' + name + ' 的资料'}
      >
        {avatar(32)}
        <strong>{name}</strong>
      </button>
    </Popover>
  );
}
