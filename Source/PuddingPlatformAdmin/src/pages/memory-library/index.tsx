import * as React from 'react';
import { useEffect, useState } from 'react';
import { history, request, useLocation, useModel } from '@umijs/max';
import { buildWorkspacePath } from '@/utils/workspaceNavigation';
import { Alert, Button, Empty, Select, Spin, Tooltip } from 'antd';
import { BookOutlined, MoonOutlined, ReloadOutlined } from '@ant-design/icons';
import { useSearchScope } from '@/components/GlobalSearch';
import {
  listWorkspaces,
  listWorkspaceAgents,
  type WorkspaceWithPermDto,
  type WorkspaceAgentDto,
} from '@/services/platform/api';
import AutoDreamStatus from '../chat/components/AutoDreamStatus';
import Notebook from './Notebook';
import './styles.less';

type Count = { agentId: string; total: number; important: number };
function MemoryArea({ path, query }: { path: string; query: string }) {
  const dream = path === '/auto-dream';
  const { initialState } = useModel('@@initialState');
  const admin = initialState?.currentUser?.access === 'admin';
  const [workspaces, setWorkspaces] = useState<WorkspaceWithPermDto[]>([]);
  const [agents, setAgents] = useState<WorkspaceAgentDto[]>([]);
  const [counts, setCounts] = useState<Count[]>([]);
  const [workspaceId, setWorkspace] = useState('');
  const [agentId, setAgent] = useState('');
  const [error, setError] = useState(false);
  const [loading, setLoading] = useState(true);
  const [attempt, retry] = useState(0);
  const refresh = () => retry((x) => x + 1);
  useEffect(() => {
    if (!admin) return;
    let active = true;
    setError(false);
    setLoading(true);
    const scope = new URLSearchParams(query);
    (async () => {
      const work = await listWorkspaces();
      if (!active) return;
      setWorkspaces(work);
      const id =
        work.find(
          (w) => w.workspaceId === (scope.get('workspaceId') || 'default'),
        )?.workspaceId || work[0]?.workspaceId;
      if (!id) return;
      setWorkspace(id);
      const [all, stats] = await Promise.all([
        listWorkspaceAgents(id),
        request<Count[]>(
          '/api/admin/memory-notes/' + encodeURIComponent(id) + '/counts',
          { skipErrorHandler: true },
        ),
      ]);
      if (!active) return;
      const size = (a: string) =>
        stats
          .filter((x) => x.agentId === a)
          .reduce((sum, x) => sum + x.total, 0);
      const available = all
        .filter(
          (a) =>
            (a.isEnabled && !a.isFrozen) || (!dream && size(a.agentId) > 0),
        )
        .sort((a, b) => size(b.agentId) - size(a.agentId));
      setAgents(available);
      setCounts(stats);
      setAgent(
        available.find((a) => a.agentId === scope.get('agentId'))?.agentId ||
          available[0]?.agentId ||
          '',
      );
    })()
      .catch(() => {
        if (active) setError(true);
      })
      .finally(() => {
        if (active) setLoading(false);
      });
    return () => {
      active = false;
    };
  }, [admin, attempt, dream, query]);
  const [dirty, setDirty] = useState(false);
  function navigate(url: string) {
    if (!dirty || window.confirm('本页有未保存的修改，放弃后离开？'))
      history.push(url);
  }
  useSearchScope({ workspaceId, agentId, agents, navigate });
  const select = (ws: string, agent?: string) =>
    navigate(
      path +
        '?' +
        new URLSearchParams(
          agent ? { workspaceId: ws, agentId: agent } : { workspaceId: ws },
        ),
    );
  const toolbar = (
    <>
      <Select
        aria-label="选择工作区"
        size={dream ? 'middle' : 'small'}
        variant={dream ? 'outlined' : 'borderless'}
        value={workspaceId}
        className="mn-scope"
        popupMatchSelectWidth={218}
        options={workspaces.map((w) => ({
          label: w.name,
          value: w.workspaceId,
        }))}
        onChange={(v) => select(v)}
      />
      <Select
        aria-label="选择智能体"
        size={dream ? 'middle' : 'small'}
        variant={dream ? 'outlined' : 'borderless'}
        className="mn-scope"
        popupMatchSelectWidth={238}
        value={agentId}
        showSearch
        optionFilterProp="label"
        options={agents.map((a) => ({
          value: a.agentId,
          label:
            (a.displayName || a.name) +
            ' · ' +
            counts
              .filter((c) => c.agentId === a.agentId)
              .reduce((sum, c) => sum + c.total, 0) +
            (dream ? ' 页' : ''),
        }))}
        onChange={(v) => select(workspaceId, v)}
      />
    </>
  );
  const switchView = (
    <Tooltip title={dream ? '查看记忆图书馆' : '查看 AutoDream'}>
      <Button
        type="text"
        size={dream ? 'middle' : 'small'}
        aria-label={dream ? '查看记忆图书馆' : '查看 AutoDream'}
        icon={dream ? <BookOutlined /> : <MoonOutlined />}
        onClick={() =>
          navigate(
            (dream ? '/memory-library?' : '/auto-dream?') +
              new URLSearchParams({ workspaceId, agentId }),
          )
        }
      >
        {dream && '记忆图书馆'}
      </Button>
    </Tooltip>
  );
  if (!admin)
    return (
      <Empty description="管理员可以在这里查看和管理记忆。">
        <Button onClick={() => history.push('/chat')}>回到聊天</Button>
      </Empty>
    );
  if (error)
    return (
      <Alert
        type="error"
        message="工作区或记忆目录加载失败，请检查连接。"
        action={<Button onClick={refresh}>重试</Button>}
      />
    );
  if (loading) return <Spin />;
  if (!agentId)
    return (
      <Empty description="这个工作区还没有可用的智能体。">
        {toolbar}
        <Button
          onClick={() =>
            history.push(
              workspaceId
                ? '/workspace/' + encodeURIComponent(workspaceId)
                : buildWorkspacePath(),
            )
          }
        >
          管理工作区
        </Button>
      </Empty>
    );
  if (dream)
    return (
      <div className="mn-dream">
        <AutoDreamStatus
          workspaceId={workspaceId}
          agentId={agentId}
          inline
          toolbar={
            <div className="mn-dream-scope">
              {toolbar}
              {switchView}
            </div>
          }
        />
      </div>
    );
  return (
    <Notebook
      workspaceId={workspaceId}
      agentId={agentId}
      initialChapterId={
        new URLSearchParams(query).get('chapterId') ?? undefined
      }
      toolbar={toolbar}
      onDirty={setDirty}
      extras={
        <>
          {switchView}
          <Tooltip title="刷新目录">
            <Button
              size="small"
              type="text"
              aria-label="刷新目录"
              icon={<ReloadOutlined />}
              onClick={() => {
                if (!dirty || window.confirm('放弃未保存的修改并刷新？')) {
                  setDirty(false);
                  refresh();
                }
              }}
            />
          </Tooltip>
        </>
      }
    />
  );
}
export default function MemoryLibraryPage() {
  const { pathname, search } = useLocation();
  return <MemoryArea key={pathname + search} path={pathname} query={search} />;
}
