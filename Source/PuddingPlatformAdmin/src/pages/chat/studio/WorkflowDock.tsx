import {
  CloseOutlined,
  DownOutlined,
  PauseCircleFilled,
  UpOutlined,
} from '@ant-design/icons';
import { useModel } from '@umijs/max';
import { Button, Tooltip } from 'antd';
import React, { useState } from 'react';
import { useLiveRun } from './FlowCard';
import { finished } from './runState';
import type { Studio } from './StudioContext';
import { PendingMenu } from './WorkflowPending';

type Run = Studio['runs'][number];

// Keep subscriptions independent of virtual row mounts. Only the selected run
// holds a stream, so long conversations cannot exhaust the HTTP connection pool.
function WatchRun({ studio, run }: { studio: Studio; run: Run }) {
  useLiveRun(run, studio.update, studio.active?.runId === run.runId);
  return null;
}

export default function WorkflowDock({ studio }: { studio: Studio }) {
  const { initialState } = useModel('@@initialState');
  const user = initialState?.currentUser;
  const storageKey =
    'pudding.workflow.hidden:' + (user?.userid || user?.name || '');
  const ongoing = studio.runs.filter((run) => !finished(run));
  return (
    <>
      {ongoing.map((run) => (
        <WatchRun key={run.runId} studio={studio} run={run} />
      ))}
      <Reminders key={storageKey} studio={studio} storageKey={storageKey} />
    </>
  );
}

function readHidden(key: string): string[] {
  try {
    const data = JSON.parse(localStorage.getItem(key) || '[]');
    if (Array.isArray(data)) return data.filter((id) => typeof id === 'string');
  } catch {
    // Storage may be unavailable in an embedded browser.
  }
  return [];
}

function Reminders({
  studio,
  storageKey,
}: {
  studio: Studio;
  storageKey: string;
}) {
  const [collapsed, collapse] = useState<string>();
  const [hidden, setHidden] = useState(() => readHidden(storageKey));
  const pending = studio.pending.filter((p) => !hidden.includes(p.key));
  const first = pending[0];
  if (!first) return null;
  const signature = JSON.stringify(pending.map((p) => p.key));
  const count = pending.length + ' 项待办';
  const hide = () => {
    const next = [...hidden, first.key].slice(-256);
    setHidden(next);
    try {
      localStorage.setItem(storageKey, JSON.stringify(next));
    } catch {
      // Keep the dismissal in memory even when storage is full.
    }
  };
  return (
    <div className="ps-workflow-dock" role="region" aria-label="工作流待办">
      {collapsed === signature ? (
        <Button
          type="text"
          size="small"
          icon={<UpOutlined />}
          aria-expanded={false}
          onClick={() => collapse(undefined)}
        >
          {count}
        </Button>
      ) : (
        <div className="ps-reminder">
          <PauseCircleFilled className="ps-wait" />
          <span role="status" title={first.label}>
            {first.prompt}
          </span>
          {pending.length > 1 && (
            <PendingMenu studio={studio} items={pending} placement="topRight">
              <Button type="text" size="small" aria-label={count}>
                <span className="ps-full-action">{count}</span>
                <span className="ps-short-action">{pending.length}</span>
                <UpOutlined />
              </Button>
            </PendingMenu>
          )}
          <Button
            size="small"
            type="link"
            aria-label={first.action}
            onClick={() =>
              studio.open('graph', undefined, first.nodeId, first.runId)
            }
          >
            <span className="ps-full-action">{first.action}</span>
            <span className="ps-short-action">查看</span>
          </Button>
          <Button
            type="text"
            size="small"
            aria-label="收起待办提醒"
            aria-expanded
            icon={<DownOutlined />}
            onClick={() => collapse(signature)}
          />
          <span className="ps-reminder-divider" aria-hidden />
          <Tooltip title="暂时隐藏">
            <Button
              type="text"
              size="small"
              aria-label="暂时隐藏"
              icon={<CloseOutlined />}
              onClick={hide}
            />
          </Tooltip>
        </div>
      )}
    </div>
  );
}
