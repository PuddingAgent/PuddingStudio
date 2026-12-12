import React from 'react';
import { createPortal } from 'react-dom';
import { Avatar, Button, Dropdown, Popover, Tooltip } from 'antd';
import { history, useModel } from '@umijs/max';
import {
  DownOutlined,
  FolderOpenOutlined,
  LayoutOutlined,
  TeamOutlined,
  SettingOutlined,
  SlidersOutlined,
} from '@ant-design/icons';
import { PuddingGlobalActions } from '@/components/GlobalActions';
import { WorkspaceNavigationHeader } from '@/components';
import type { Studio } from './StudioContext';

type Slots = {
  studio: Studio | null;
  leading?: React.ReactNode;
  workspace: React.ReactNode;
  board: React.ReactNode;
  team: React.ReactElement;
  goal: React.ReactNode;
  focus: React.ReactNode;
  balance: React.ReactNode;
  historySearch: React.ReactNode;
  checkpoint: React.ReactNode;
  more: React.ReactNode;
};

function Settings({ balance }: Pick<Slots, 'balance'>) {
  const { initialState } = useModel('@@initialState');
  return (
    <Popover
      trigger="click"
      placement="topLeft"
      title="工作空间设置"
      content={
        <div className="ps-stack">
          {balance}
          <PuddingGlobalActions variant="chat" hideHelp />
          {initialState?.currentUser?.access === 'admin' && (
            <Button
              type="text"
              icon={<SettingOutlined />}
              onClick={() => history.push('/')}
            >
              系统管理
            </Button>
          )}
        </div>
      }
    >
      <Button
        type="text"
        aria-label="工作空间设置"
        icon={<SlidersOutlined />}
      />
    </Popover>
  );
}

export default function StudioHeader(props: Slots) {
  const {
    studio,
    leading,
    workspace,
    board,
    team,
    goal,
    focus,
    balance,
    historySearch,
    checkpoint,
    more,
  } = props;
  // ChatMain can also be embedded on its own, without the Studio sidebar.
  if (!studio)
    return (
      <WorkspaceNavigationHeader
        leading={leading}
        crumbs={[]}
        hideGlobalHelp
        controls={
          <>
            {workspace}
            {board}
            {team}
            {goal}
          </>
        }
        extraActions={
          <>
            {focus}
            {balance}
            {historySearch}
            {checkpoint}
            {more}
          </>
        }
      />
    );
  const active = studio.active;
  const members = studio.agents.filter(
    (a) =>
      a.agentId === studio.agentId ||
      active?.definition?.nodes.some((n) => n.targetAgentId === a.agentId),
  );
  const title =
    active?.title ||
    studio.title ||
    members[0]?.displayName ||
    members[0]?.name ||
    '新对话';
  const teamTrigger = React.cloneElement(
    team as React.ReactElement<React.ComponentProps<typeof Button>>,
    {
      className: 'ps-team',
      icon: undefined,
      children: (
        <>
          {members.length ? (
            <Avatar.Group size={24}>
              {members.slice(0, 3).map((a) => (
                <Avatar
                  className="ps-avatar"
                  key={a.agentId}
                  src={
                    a.avatarId === 'neutral' ||
                    a.avatarUrl?.endsWith('/agent-avatar-neutral.png')
                      ? undefined
                      : a.avatarUrl
                  }
                >
                  {(a.displayName || a.name).slice(0, 1)}
                </Avatar>
              ))}
            </Avatar.Group>
          ) : (
            <TeamOutlined />
          )}
          <span className="ps-label">
            {members.length > 1 ? members.length + ' 位智能体' : '子代理'}
          </span>
        </>
      ),
    },
  );
  return (
    <header className="ps-head">
      {studio.footer &&
        createPortal(
          <>
            <FolderOpenOutlined />
            {workspace}
            <Settings balance={balance} />
          </>,
          studio.footer,
        )}
      {studio.goal && createPortal(goal, studio.goal)}
      {studio.search && createPortal(historySearch, studio.search)}
      {leading}
      <Dropdown
        trigger={['click']}
        menu={{
          items: [
            ...studio.runs.map((r) => ({
              key: r.runId,
              label: r.title,
              onClick: () => studio.choose(r.runId),
            })),
            {
              key: 'all',
              label: '查看所有任务',
              onClick: () => studio.open('tasks'),
            },
            { key: 'new', label: '新任务', onClick: () => studio.open('new') },
          ],
          selectedKeys: active ? [active.runId] : [],
        }}
      >
        <button type="button" className="ps-link ps-title">
          <strong title={title}>{title}</strong>
          <DownOutlined />
        </button>
      </Dropdown>
      <div className="ps-stretch" />
      <div className="ps-focus">{focus}</div>
      <Tooltip title="查看子代理">{teamTrigger}</Tooltip>
      <Button
        className="ps-detail"
        type="text"
        icon={<LayoutOutlined />}
        aria-label="任务详情"
        onClick={() => studio.open('details')}
      >
        <span className="ps-label">任务详情</span>
      </Button>
      {more}
    </header>
  );
}
