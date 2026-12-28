import { worktreeName } from '@/components/git/worktreeName';
import { Modal, Space } from 'antd';
import React from 'react';
import { useTaskNumbers } from './useTaskNumbers';
import type { TaskResourceConflict } from '@/services/platform/taskResourcesApi';

export function ConflictSummary({ workspace, hits }: { workspace: string; hits: TaskResourceConflict[] }) {
  const numberFor = useTaskNumbers(workspace, hits.map(hit => hit.taskId));
  return (
    <Space direction="vertical" size={6} style={{ overflowWrap: 'anywhere' }}>
      {hits.map((hit) => (
        <div key={hit.taskId}>
          <strong>{[numberFor(hit.taskId), hit.title].filter(Boolean).join(' ')}</strong>
          {hit.paths.length > 0 && <div>重叠路径 · {hit.paths.join('、')}</div>}
          {hit.worktree && <div>同一工作树 · {worktreeName(hit.worktree)}</div>}
          {hit.branch && <div>同一分支 · {hit.branch}</div>}
        </div>
      ))}
      <div>请先协调修改顺序，或调整写入范围、工作树和分支。</div>
    </Space>
  );
}

export function confirmConflicts(workspace: string, hits: TaskResourceConflict[]) {
  return new Promise<boolean>(resolve => {
    Modal.confirm({
      title: '可能与其他任务同时修改相同资源',
      content: <ConflictSummary workspace={workspace} hits={hits} />,
      okText: '已核对，继续执行',
      cancelText: '取消',
      autoFocusButton: 'cancel',
      onOk: () => resolve(true),
      onCancel: () => resolve(false),
    });
  });
}
