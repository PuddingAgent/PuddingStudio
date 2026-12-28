import React, { useMemo, useState } from 'react';
import { Alert, Button, Input, Select, Spin, Switch, Typography } from 'antd';
import { taskDagApi, type TaskDependencyFields } from '@/services/taskDagApi';
import { taskTitleWithNumber } from './taskNumber';
import { reachable, useTaskDag } from './useTaskDag';

interface Props {
  workspace: string;
  taskId?: string;
  title: string;
  value: TaskDependencyFields;
  onChange: (patch: TaskDependencyFields) => void;
  disabled?: boolean;
}

// Only send dirty fields. An untouched or unavailable graph must never clear existing edges.
export async function validateDependencies(workspace: string, taskId: string, fields: TaskDependencyFields) {
  if (!fields.dependsOnTaskIds?.length) return;
  const validation = await taskDagApi(workspace).validate(taskId, fields.dependsOnTaskIds);
  if (!validation.valid) throw validation.invalidItems[0];
}

export function TaskDependencyEditor({ workspace, taskId, title, value, onChange, disabled }: Props) {
  const [opened, setOpened] = useState(false);
  const active = !!taskId || opened;
  const { graph, nodes, failed, refresh } = useTaskDag(workspace, active);
  const current = taskId ? nodes.get(taskId) : undefined;
  const unavailable = failed || (!!taskId && !!graph && !current);
  const locked = disabled || (!!taskId && !current);
  const selected = value.dependsOnTaskIds ?? current?.predecessorIds ?? [];
  const early = useMemo(() => {
    const edges = graph?.edges?.filter(edge => edge.successorTaskId === taskId);
    return !!edges?.length && edges.every(edge => edge.allowEarlyResearch);
  }, [graph, taskId]);
  const allowEarly = value.allowEarlyResearch ?? early;
  const parallelGroup = value.parallelGroup === undefined ? current?.parallelGroup : value.parallelGroup;
  const options = useMemo(() => {
    const successors = taskId ? reachable(nodes, taskId, 'successorIds') : new Set<string>();
    return Array.from(nodes.values(), task => {
      const disabledHint = task.taskId === taskId ? '任务不能依赖自身' :
        successors.has(task.taskId) ? '选择该项将构成循环依赖' : '';
      return { value: task.taskId, label: taskTitleWithNumber(task), disabled: !!disabledHint, disabledHint };
    });
  }, [nodes, taskId]);

  const changeEdges = (ids: string[], allow: boolean) => onChange({
    ...value, dependsOnTaskIds: ids, allowEarlyResearch: allow && !!ids.length,
    replaceDependencies: taskId ? true : undefined,
  });
  const titles = (ids: string[]) => ids.map(id => {
    const node = nodes.get(id);
    return node ? taskTitleWithNumber(node) : '关联任务';
  }).join('、') || '无';
  return <div style={{ marginBottom: 16, display: 'grid', gap: 8, minWidth: 0 }}>
    <div style={{ display: 'flex', alignItems: 'center', justifyContent: 'space-between' }}>
      <span>前置依赖（须先完成）</span>
      {selected.length > 0 && <Button disabled={locked} size="small" type="link"
        onClick={() => changeEdges([], false)}>清空前置</Button>}
    </div>
    <Select mode="multiple" allowClear showSearch aria-label="前置依赖（须先完成）"
      style={{ width: '100%', minWidth: 0 }} maxTagCount={3}
      placeholder="按标题或任务编号搜索" value={selected} options={options} disabled={locked}
      onOpenChange={open => { if (open) setOpened(true); }}
      onFocus={() => setOpened(true)}
      loading={active && !graph && !failed}
      notFoundContent={active && !graph && !failed ? <Spin size="small" /> :
        <Button type="link" onClick={refresh}>没有匹配的任务，刷新候选</Button>}
      filterOption={(text, option) => `${option?.label} ${option?.value}`.toLowerCase().includes(text.trim().toLowerCase())}
      labelRender={({ label }) => label ?? '关联任务'}
      optionRender={({ data }) => <div title={data.disabledHint || data.label}>
        {data.label}{data.disabledHint && `（${data.disabledHint}）`}
      </div>}
      onChange={ids => changeEdges(ids, allowEarly)} />
    {unavailable && <Alert type="warning" message="未能读取依赖，保存其他信息会保留原有依赖。"
      action={<Button size="small" onClick={refresh}>重新加载</Button>} />}
    <div style={{ display: 'flex', alignItems: 'center', gap: 12, flexWrap: 'wrap' }}>
      <label style={{ flex: '1 1 155px' }}>并行组（可选）
        <Input aria-label="并行组（可选）" placeholder="例如 前端开发" maxLength={64} allowClear
          disabled={locked} value={parallelGroup ?? ''}
          onChange={event => onChange({ ...value, parallelGroup: event.target.value || null })} />
      </label>
      <span>
        <Switch aria-label="允许前置未完先做只读调研" checked={allowEarly}
          disabled={locked || !selected.length} onChange={checked => changeEdges(selected, checked)} />
        {' '}允许前置未完先做只读调研
      </span>
    </div>
    <Typography.Text type="secondary" style={{ fontSize: 12, overflowWrap: 'anywhere' }}>
      前置：{taskId && !current ? '待读取' : titles(selected)} → 本任务：{title.trim() || '待命名'} → 后续：{taskId && !current ? '待读取' : titles(current?.successorIds ?? [])}
    </Typography.Text>
  </div>;
}
