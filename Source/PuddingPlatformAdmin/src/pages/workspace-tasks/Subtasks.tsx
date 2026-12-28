import React, { useContext, useMemo, useState } from 'react';
import { Alert, Button, Input, Select, Space, Tag, theme } from 'antd';
import { plainText } from '@/taskPresentation';
import { useTaskDag } from '@/components/tasks/useTaskDag';
import { createTask } from '@/services/platform/api';
import { executor } from '@/services/platform/taskExecution';
import { dependencyError, type TaskDagNodeDto } from '@/services/taskDagApi';
import { DependencyStatus, TaskDagContext } from './TaskDagContext';
import { TASK_PRIORITY_LABELS, TASK_STATUS_LABELS, type TaskDto } from './types';
import { setTaskParent, useTaskFamilies } from './useTaskFamilies';
import { compareSubtasks, subtaskProgress } from './workbench';
import { DefectBadges, formatTaskDisplayKey, taskTitleWithNumber } from '@/components/tasks/taskDisplay';
import { useTaskBoardStyles } from './styles';

type Changed = (task: TaskDto) => void;

export function AddSubtask({ parent, onChanged, inline = false, candidates }: {
  parent: TaskDto; onChanged: Changed; inline?: boolean; candidates?: TaskDagNodeDto[];
}) {
  const [open, setOpen] = useState(inline);
  const [title, setTitle] = useState('');
  const [depends, setDepends] = useState<string[]>([]);
  const [saving, setSaving] = useState(false);
  const [error, setError] = useState('');
  if (parent.parentTaskId) return null;
  async function save() {
    if (!title.trim() || saving) return;
    setSaving(true);
    setError('');
    try {
      const child = await createTask(parent.workspaceId, {
        title: title.trim(), parentTaskId: parent.taskId, moduleId: parent.moduleId,
        milestoneId: parent.milestoneId, dispatchPolicyTemplateId: parent.dispatchPolicyTemplateId,
        dependsOnTaskIds: depends.length ? depends : undefined,
      });
      if (child.parentTaskId !== parent.taskId) {
        setTitle('');
        setError('任务已创建但未关联，请刷新后选择已有任务。');
        onChanged(child);
        return;
      }
      setTitle('');
      setDepends([]);
      setOpen(inline);
      onChanged(child);
    } catch (e) {
      setError(dependencyError(e) ?? '未能创建子任务，请检查任务和前置条件后重试。');
    } finally { setSaving(false); }
  }
  if (!open) return <Button type="link" size="small" data-add-subtask
    aria-label={'为' + parent.title + '添加子任务'} onClick={() => setOpen(true)}>+ 子任务</Button>;
  return <div style={{ display: 'grid', gap: 5, minWidth: 0 }}>
    <div style={{ display: 'flex', gap: 6, flexWrap: 'wrap' }}>
      <Input size="small" maxLength={160} aria-label="子任务标题" placeholder="输入子任务标题，回车创建"
        style={{ minWidth: 148, flex: 1 }} autoFocus={!inline} disabled={saving} value={title}
        onChange={e => setTitle(e.target.value)}
        onPressEnter={e => { if (!e.nativeEvent.isComposing) { e.preventDefault(); void save(); } }}
        onKeyDown={e => { if (e.key === 'Escape' && !inline) setOpen(false); }} />
      <Button size="small" type="primary" disabled={!title.trim()} loading={saving} onClick={save}>添加</Button>
      {!inline && <Button size="small" disabled={saving} onClick={() => setOpen(false)}>取消</Button>}
    </div>
    {!!candidates?.length && <Select mode="multiple" size="small" style={{ width: '100%' }}
      allowClear optionFilterProp="label" aria-label="子任务前置任务" placeholder="可选前置任务"
      maxTagCount={2} disabled={saving} value={depends} onChange={setDepends}
      options={candidates.map(t => ({ value: t.taskId, label: taskTitleWithNumber(t) }))} />}
    {error && <Alert type="warning" message={plainText(error)} action={
      title.trim() ? <Button size="small" onClick={save}>重试</Button> :
        <Button size="small" onClick={() => setError('')}>知道了</Button>} />}
  </div>;
}

export function SubtaskRow({ task, names, onOpen, compact, extra }: {
  task: TaskDto; names?: Record<string, string>; onOpen: Changed; compact?: boolean; extra?: React.ReactNode;
}) {
  const { token } = theme.useToken();
  const owner = executor(task, id => names?.[id] || id).label;
  const color = task.status === 'Completed' ? token.colorSuccess :
    ['Blocked', 'Failed'].includes(task.status) ? token.colorError :
    task.status === 'InProgress' ? token.colorPrimary : token.colorTextSecondary;
  return <div style={{ display: 'flex', gap: 5, alignItems: 'center', flexWrap: 'wrap', fontSize: 12 }}>
    <span
      data-task-display-key
      style={{
        fontFamily: "'Cascadia Code', 'Fira Code', 'JetBrains Mono', monospace",
        fontSize: 11.5,
        color: token.colorTextSecondary,
        flexShrink: 0,
      }}
    >
      {formatTaskDisplayKey(task)}
    </span>
    <DefectBadges workItemKind={task.workItemKind} defectSeverity={task.defectSeverity} compact />
    <button type="button" style={{ border: 0, padding: '4px 0', background: 'none', cursor: 'pointer',
      color: token.colorText, flex: '1 1 110px', textAlign: 'left', overflowWrap: 'anywhere' }}
      onClick={() => onOpen(task)}>
      <span style={{ color }} title={TASK_STATUS_LABELS[task.status]}>● </span>{task.title}
    </button>
    {!compact && <><Tag>{TASK_STATUS_LABELS[task.status]}</Tag>
      <Tag>{TASK_PRIORITY_LABELS[task.priority]}</Tag><DependencyStatus task={task} /></>}
    <span title={owner} style={{ maxWidth: compact ? '45%' : '100%', overflow: 'hidden',
      whiteSpace: 'nowrap', textOverflow: 'ellipsis', color: token.colorTextSecondary }}>{owner}</span>
    {extra}
  </div>;
}

export function Subtasks({ task, names, onOpen, onChanged, readOnly }: {
  task: TaskDto; names?: Record<string, string>; onOpen: Changed; onChanged: Changed; readOnly?: boolean;
}) {
  const { styles } = useTaskBoardStyles();
  const dag = useContext(TaskDagContext);
  const source = useMemo(() => [task], [task, dag?.nodes]);
  const family = useTaskFamilies(task.workspaceId, source, false, source, true);
  const [busy, setBusy] = useState(false);
  const [error, setError] = useState('');
  const children = family.all
    .filter(t => t.parentTaskId === task.taskId)
    .slice()
    .sort(compareSubtasks);
  const parent = family.all.find(t => t.taskId === task.parentTaskId);
  const candidates = Array.from(dag?.nodes.values() ?? []).filter(n => n.taskId !== task.taskId && !n.isExternalAnchor);
  const hasChildren = new Set(candidates.map(n => n.parentTaskId));
  const choices = candidates.filter(n => !n.parentTaskId && !n.isContainer && !hasChildren.has(n.taskId));
  function changed(updated: TaskDto) {
    family.reload();
    onChanged(updated);
  }
  async function move(child: Pick<TaskDto, 'taskId' | 'version'>, id: string | null) {
    if (readOnly || busy) return;
    setError('');
    setBusy(true);
    try { changed(await setTaskParent(task.workspaceId, child, id)); }
    catch { setError('关联未更新，任务可能已有变动。请刷新后重新选择。'); }
    finally { setBusy(false); }
  }
  function detach(t: TaskDto) {
    return !readOnly && <Button size="small" type="link" disabled={busy}
      onClick={() => move(t, null)}>提升为顶层任务</Button>;
  }
  const current = family.all.find(t => t.taskId === task.taskId) ?? task;
  return <section className={styles.sectionCard} aria-label="子任务">
    <div className={styles.sectionHeader}>
      <span className={styles.sectionTitle}>{task.parentTaskId ? '所属任务' : '子任务'}</span>
      {!task.parentTaskId && <Tag>已完成 {subtaskProgress(current, children)}</Tag>}
    </div>
    {(family.failed || error) && <Alert type="warning" message={plainText(error, '暂时无法读取关联任务。')}
      action={<Button size="small" onClick={() => { setError(''); family.reload(); onChanged(task); }}>刷新</Button>} />}
    {task.parentTaskId ? <Space wrap>
      {parent && <Button type="link" size="small" onClick={() => onOpen(parent)}>{parent.title}</Button>}
      {detach(task)}
    </Space> : <div style={{ display: 'grid', gap: 8 }}>
      {dag?.failed && <Alert type="warning" message="无法读取依赖和可关联的任务。"
        action={<Button size="small" onClick={dag.refresh}>重试</Button>} />}
      {children.map(t => <SubtaskRow key={t.taskId} task={t} names={names} onOpen={onOpen} extra={detach(t)} />)}
      {!readOnly && <>
        <AddSubtask parent={current} onChanged={changed} candidates={candidates} inline />
        {!!choices.length && <Select showSearch optionFilterProp="label" value={null} disabled={busy}
          aria-label="关联已有任务" placeholder="选择已有顶层任务作为子任务" style={{ width: '100%' }}
          options={choices.map(t => ({ value: t.taskId, label: taskTitleWithNumber(t) }))}
          onChange={id => { const target = choices.find(t => t.taskId === id); if (target) void move(target, task.taskId); }} />}
      </>}
    </div>}
  </section>;
}

// Studio opens its own task room instead of the workbench drawer.
export function StudioSubtasks(props: React.ComponentProps<typeof Subtasks> & { revision: number }) {
  const dag = useTaskDag(props.task.workspaceId, true, props.revision);
  return <TaskDagContext.Provider value={dag}><Subtasks {...props} /></TaskDagContext.Provider>;
}
