import { useLocation, useParams } from '@umijs/max';
import { App } from 'antd';
import React, { useEffect, useState } from 'react';
import { listWorkspaceAgents, type WorkspaceAgentDto } from '@/services/platform/api';
import { WorkflowStudioView } from '../workspace-tasks/WorkflowStudioView';

export default function WorkflowStudioPage() {
  const params = useParams();
  const { search } = useLocation();
  const id = params.id || new URLSearchParams(search).get('workspace') || 'default';
  const { message } = App.useApp();
  const [agents, setAgents] = useState<WorkspaceAgentDto[]>([]);
  useEffect(() => {
    let active = true;
    setAgents([]);
    listWorkspaceAgents(id).then(items => { if (active) setAgents(items); })
      .catch(() => { if (active) message.error('工作区代理加载失败'); });
    return () => { active = false; };
  }, [id, message]);
  return <main style={{ height: '100dvh' }}><WorkflowStudioView key={id} workspaceId={id} agents={agents}
    initialGraphId={new URLSearchParams(search).get('graphId')} /></main>;
}
