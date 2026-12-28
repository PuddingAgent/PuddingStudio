import { worktreeName } from '@/components/git/worktreeName';
import { Modal, Space } from 'antd';
import React from 'react';
import type { TaskResourceConflict } from '@/services/platform/taskResourcesApi';

export function ConflictSummary({ hits }: { hits: TaskResourceConflict[] }) {
  return (
    <Space direction="vertical" size={6} style={{ overflowWrap: 'anywhere' }}>
      {hits.map((hit) => (
        <div key={hit.taskId}>
          <strong title={hit.taskId}>#{hit.taskId.slice(0, 8)} {hit.title}</strong>
          {hit.paths.length > 0 && <div>重叠路径 · {hit.paths.join('、')}</div>}
          {hit.worktree && <div>同一工作树 · {worktreeName(hit.worktree)}</div>}
          {hit.branch && <div>同一分支 · {hit.branch}</div>}
        </div>
      ))}
      <div>请先协调修改顺序，或调整写入范围、工作树和分支。</div>
    </Space>
  );
}

export function confirmConflicts(hits: TaskResourceConflict[]) {
  return new Promise<boolean>(resolve => {
    Modal.confirm({
      title: '可能与其他任务同时修改相同资源',
      content: <ConflictSummary hits={hits} />,
      okText: '已核对，继续执行',
      cancelText: '取消',
      autoFocusButton: 'cancel',
      onOk: () => resolve(true),
      onCancel: () => resolve(false),
    });
  });
}
