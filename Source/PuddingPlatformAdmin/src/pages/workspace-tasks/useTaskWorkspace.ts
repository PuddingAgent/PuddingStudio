import { useEffect, useMemo, useState } from 'react';
import { App } from 'antd';
import {
  getWorkspace,
  listWorkspaceAgents,
  type WorkspaceAgentDto,
  type WorkspaceWithPermDto,
} from '@/services/platform/api';
import { isWorkspaceAccessDeniedError } from '@/utils/workspaceAccessEvents';

export function useTaskWorkspace(workspaceId: string) {
  const { message } = App.useApp();
  const [workspace, setWorkspace] = useState<WorkspaceWithPermDto | null>(null);
  const [agents, setAgents] = useState<WorkspaceAgentDto[]>([]);
  const [accessDenied, setAccessDenied] = useState(false);
  const [loadingWorkspace, setLoadingWorkspace] = useState(true);

  // ─── 初始加载：工作区 + Agent ──────────────────────────────────────────
  useEffect(() => {
    let active = true;
    setAccessDenied(false);
    (async () => {
      try {
        const [ws, agentList] = await Promise.all([
          getWorkspace(workspaceId),
          listWorkspaceAgents(workspaceId),
        ]);
        if (!active) return;
        setWorkspace(ws);
        setAgents(agentList);
      } catch (err: unknown) {
        if (!active) return;
        if (isWorkspaceAccessDeniedError(err)) {
          setWorkspace(null);
          setAgents([]);
          setAccessDenied(true);
          return;
        }
        message.error('加载工作区失败');
      } finally {
        if (active) setLoadingWorkspace(false);
      }
    })();
    return () => {
      active = false;
    };
    // eslint-disable-next-line react-hooks/exhaustive-deps
  }, [workspaceId]);

  // 和 Studio 一样，未知执行者保留实际 ID。
  const agentNameMap = useMemo<Record<string, string>>(() => {
    const map: Record<string, string> = {};
    for (const agent of agents) {
      map[agent.agentId] = agent.displayName || agent.name || '智能体';
    }
    return map;
  }, [agents]);

  return { workspace, agents, accessDenied, loadingWorkspace, agentNameMap };
}
