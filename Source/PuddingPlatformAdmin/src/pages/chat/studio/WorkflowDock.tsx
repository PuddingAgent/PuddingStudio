import { DownOutlined, PauseCircleFilled, UpOutlined } from '@ant-design/icons';
import { Button, Dropdown } from 'antd';
import React, { useState } from 'react';
import { normalizeNodeStatus } from '@/services/platform/taskStatus';
import { finished, needsApproval, needsUser, useLiveRun } from './FlowCard';
import type { Studio } from './StudioContext';

type Run = Studio['runs'][number];

// Keep subscriptions independent of virtual row mounts. Only the selected run
// holds a stream, so long conversations cannot exhaust the HTTP connection pool.
function WatchRun({ studio, run }: { studio: Studio; run: Run }) {
  useLiveRun(run, studio.update, studio.active?.runId === run.runId);
  return null;
}

export default function WorkflowDock({ studio }: { studio: Studio }) {
  const [collapsed, collapse] = useState<string>();
  const ongoing = studio.runs.filter((run) => !finished(run));
  const pending = ongoing.flatMap((run) =>
    run.nodes.flatMap((node) => {
      const state = normalizeNodeStatus(node.status);
      if (!needsUser(state)) return [];
      const approval = needsApproval(state);
      return [{
        key: JSON.stringify([run.runId, node.nodeId, node.attempt, state]),
        label: run.title + ' · ' + node.title,
        prompt: node.title + (approval ? ' 等你确认' : ' 等你回复'),
        action: approval ? '查看并决定' : '去回复',
        open: () => studio.open('graph', undefined, node.nodeId, run.runId),
      }];
    }),
  );
  const first = pending[0];
  const signature = JSON.stringify(pending.map((p) => p.key));
  const count = pending.length + ' 项待办';
  return (
    <>
      {ongoing.map((run) => (
        <WatchRun key={run.runId} studio={studio} run={run} />
      ))}
      {first && (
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
              <span role="status" title={first.label}>{first.prompt}</span>
              {pending.length > 1 && (
                <Dropdown
                  trigger={['click']}
                  placement="topRight"
                  menu={{
                    items: pending.map(({ key, label, open }) => ({
                      key,
                      label: <span className="ps-pending-label">{label}</span>,
                      onClick: open,
                    })),
                    style: { maxHeight: '45vh', overflowY: 'auto' },
                  }}
                >
                  <Button type="text" size="small">{count} <UpOutlined /></Button>
                </Dropdown>
              )}
              <Button size="small" type="link" onClick={first.open}>
                {first.action}
              </Button>
              <Button
                type="text"
                size="small"
                aria-label="收起待办提醒"
                aria-expanded
                icon={<DownOutlined />}
                onClick={() => collapse(signature)}
              />
            </div>
          )}
        </div>
      )}
    </>
  );
}
