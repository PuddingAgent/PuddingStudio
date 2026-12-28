import { ResponsiveDrawer as Drawer } from '@/components/ResponsiveOverlay';
import { worktreeName } from '@/components/git/worktreeName';
import { TeamOutlined } from '@ant-design/icons';
import { Alert, Button, Card, Space, Spin, Typography } from 'antd';
import React, { useEffect, useRef, useState } from 'react';
import { useTaskNumbers } from '@/components/tasks/useTaskNumbers';
import { getTask } from '@/services/platform/api';
import { getAgentActivity, type AgentTaskActivity } from '@/services/platform/taskResourcesApi';
import type { TaskDto } from './types';

export function AgentTaskSidebar({ workspace, names, onOpen }: {
  workspace: string;
  names: Record<string, string>;
  onOpen: (task: TaskDto) => void;
}) {
  const [open, setOpen] = useState(false);
  const [revision, setRevision] = useState(0);
  return (
    <>
      <Button size="small" icon={<TeamOutlined />} onClick={() => setOpen(true)}>智能体任务</Button>
      <Drawer title="智能体任务" width="min(400px, 95vw)" open={open} onClose={() => setOpen(false)}
        extra={<Button size="small" onClick={() => setRevision(n => n + 1)}>刷新</Button>}>
        {open && <ActivityList key={JSON.stringify([workspace, revision])} workspace={workspace} names={names}
          onOpen={task => { setOpen(false); onOpen(task); }} />}
      </Drawer>
    </>
  );
}

function ActivityList({ workspace, names, onOpen }: React.ComponentProps<typeof AgentTaskSidebar>) {
  const [rows, setRows] = useState<AgentTaskActivity[]>();
  const numberFor = useTaskNumbers(workspace, rows?.map(row => row.activeTaskId) ?? []);
  const [failed, setFailed] = useState(false);
  const [loading, setLoading] = useState<string>();
  const [detailError, setDetailError] = useState(false);
  const mounted = useRef(false);
  useEffect(() => {
    mounted.current = true;
    let active = true;
    let timer: number;
    async function load() {
      try {
        const next = await getAgentActivity(workspace);
        if (!active) return;
        setRows(next);
        setFailed(false);
      } catch {
        if (!active) return;
        setRows(undefined);
        setFailed(true);
      }
      timer = window.setTimeout(load, 5000);
    }
    void load();
    return () => { active = mounted.current = false; window.clearTimeout(timer); };
  }, [workspace]);

  async function show(id: string) {
    setLoading(id);
    setDetailError(false);
    try {
      const task = await getTask(workspace, id);
      if (mounted.current) onOpen(task);
    } catch {
      if (mounted.current) { setDetailError(true); setLoading(undefined); }
    }
  }

  if (failed) return <Alert type="error" showIcon message="无法获取当前任务，请点击右上角刷新。" />;
  if (!rows) return <Spin aria-label="正在加载智能体任务" />;
  const byAgent = new Map(rows.map(row => [row.agentId, row]));
  const ids = Object.keys(names).sort((a, b) => Number(byAgent.has(b)) - Number(byAgent.has(a)));
  return (
    <Space direction="vertical" style={{ width: '100%' }}>
      {detailError && <Alert type="error" message="暂时无法打开详情，请重新点击任务。" />}
      {!ids.length && <Typography.Text>没有可见的智能体，请刷新名录。</Typography.Text>}
      {ids.map(id => {
        const row = byAgent.get(id);
        return (
          <Card key={id} size="small" style={{ overflowWrap: 'anywhere' }}>
            <Typography.Text strong>{names[id]}</Typography.Text>
            {!row ? <Typography.Text type="secondary"> · 暂无在办任务</Typography.Text> : (
              <>
                <Button type="link" size="small" style={{ height: 'auto', padding: 0, whiteSpace: 'normal', textAlign: 'left', display: 'block', width: '100%' }}
                  loading={loading === row.activeTaskId} disabled={!!loading && loading !== row.activeTaskId}
                  onClick={() => void show(row.activeTaskId)}>
                  {[numberFor(row.activeTaskId), row.activeTaskTitle].filter(Boolean).join(' ')}
                </Button>
                {row.worktree && <div>工作树 · {worktreeName(row.worktree)}</div>}
                {row.branch && <div>分支 · {row.branch}</div>}
                <Typography.Text type="secondary">开始于 {new Date(row.startedAtUtc).toLocaleString()}</Typography.Text>
              </>
            )}
          </Card>
        );
      })}
    </Space>
  );
}
