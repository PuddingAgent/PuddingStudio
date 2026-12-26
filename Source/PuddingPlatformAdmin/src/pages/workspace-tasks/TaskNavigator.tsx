import React, { useEffect, useState } from 'react';
import { App, Button, Input, Popconfirm, Progress, Select, Space, Tag, Tooltip } from 'antd';
import { DeleteOutlined, EditOutlined, FolderOutlined, PlusOutlined, RightOutlined } from '@ant-design/icons';
import dayjs from 'dayjs';
import { LABEL_COLORS, type TaskModule, type MilestoneProgress, type TaskMilestone, type TaskLabel, type TaskSavedView } from './types';
import { descendants, labelColors, readView, type ListFilter, type ViewFilter, type FieldChange } from './workbench';
import type { Organization } from './useTaskOrganization';
import { useTaskBoardStyles } from './styles';

export const dragType = 'application/x-pudding-task';
type Edit =
  | { type: 'modules'; item?: TaskModule; parent?: string }
  | { type: 'labels'; item?: TaskLabel }
  | { type: 'milestones'; item?: TaskMilestone }
  | { type: 'views'; item?: TaskSavedView };

interface Props {
  readOnly?: boolean;
  data: Organization;
  current: ViewFilter;
  onFilter: (filter: ListFilter) => void;
  onApply: (view: ViewFilter) => void;
  onDrop: (change: FieldChange) => void;
  onCollapse: () => void;
}
const titles = { modules: '模块', labels: '标签', milestones: '里程碑', views: '收藏视图' };
const colors = ['灰', '红', '橙', '琥珀', '绿', '青', '蓝', '紫', '粉'];
const statuses = { active: '进行中', completed: '已完成', archived: '已归档' };

function InlineEditor({ edit, data, current, save, close }: Pick<Props, 'data' | 'current'> & {
  edit: Edit; save: (action: () => Promise<unknown>) => void; close: () => void;
}) {
  const module = edit.type === 'modules' ? edit.item : undefined;
  const milestone = edit.type === 'milestones' ? edit.item : undefined;
  const [name, setName] = useState(edit.item && 'name' in edit.item ? edit.item.name : milestone?.title ?? '');
  const [colorToken, setColor] = useState<TaskLabel['colorToken']>(edit.type === 'labels' && edit.item ? edit.item.colorToken : 'blue');
  const [parentModuleId, setParent] = useState(edit.type === 'modules' ? module?.parentModuleId ?? edit.parent : undefined);
  const [paths, setPaths] = useState(module?.defaultWriteScopes.join('\n') ?? '');
  const [date, setDate] = useState(milestone?.targetDateUtc ? dayjs(milestone.targetDateUtc).format('YYYY-MM-DD') : '');
  const [status, setStatus] = useState(milestone?.status ?? 'active');
  const forbidden = module ? descendants(data.modules, module.moduleId) : new Set<string>();
  const submit = async () => {
    const title = name.trim();
    const { api } = data;
    switch (edit.type) {
      case 'modules': {
        const body = { name: title, parentModuleId, defaultWriteScopes: paths.split('\n').map(s => s.trim()).filter(Boolean) };
        return module ? api.modules.update(module.moduleId, { ...body, clearParent: !parentModuleId }) : api.modules.create(body);
      }
      case 'labels': {
        const body = { name: title, colorToken };
        return edit.item ? api.labels.update(edit.item.labelId, body) : api.labels.create(body);
      }
      case 'milestones': {
        const body = { title, status, targetDateUtc: date ? dayjs(date).endOf('day').toISOString() : undefined };
        return milestone ? api.milestones.update(milestone.milestoneId, { ...body, clearTargetDate: !date }) : api.milestones.create(body);
      }
      case 'views':
        return edit.item ? api.views.update(edit.item.viewId, { name: title }) :
          api.views.create({ name: title, filterJson: JSON.stringify(current) });
    }
  };
  return <form style={{ display: 'grid', gap: 6, padding: '6px 0' }}
    onSubmit={e => { e.preventDefault(); if (name.trim()) save(submit); }}>
    <Input size="small" autoFocus required aria-label={titles[edit.type] + '名称'} placeholder={titles[edit.type] + '名称'}
      value={name} onChange={e => setName(e.target.value)} />
    {edit.type === 'modules' && <>
      <Select size="small" aria-label="上级模块" allowClear placeholder="顶层模块" value={parentModuleId} onChange={setParent}
        options={data.modules.filter(m => !forbidden.has(m.moduleId)).map(m => ({ value: m.moduleId, label: m.name }))} />
      <Input.TextArea aria-label="默认代码路径" placeholder="默认代码路径，每行一条" value={paths}
        onChange={e => setPaths(e.target.value)} autoSize={{ minRows: 2, maxRows: 4 }} />
    </>}
    {edit.type === 'labels' && <Select size="small" aria-label="标签颜色" value={colorToken} onChange={setColor}
      options={LABEL_COLORS.map((value, i) => ({ value, label: <Tag color={labelColors[value]}>{colors[i]}</Tag> }))} />}
    {edit.type === 'milestones' && <>
      <Input size="small" aria-label="目标日期" type="date" value={date} onChange={e => setDate(e.target.value)} />
      <Select size="small" aria-label="里程碑状态" value={status} onChange={setStatus}
        options={Object.entries(statuses).map(([value, label]) => ({ value, label }))} />
    </>}
    <Space size={4}>
      <Button size="small" type="primary" htmlType="submit" disabled={!name.trim()}>保存</Button>
      <Button size="small" onClick={close}>取消</Button>
    </Space>
  </form>;
}

function MilestoneSummary({ item, data }: { item: TaskMilestone; data: Organization }) {
  const [progress, setProgress] = useState<MilestoneProgress>();
  const [failed, setFailed] = useState(false);
  const [retry, setRetry] = useState(0);
  useEffect(() => {
    let active = true;
    setFailed(false);
    data.api.progress(item.milestoneId).then(p => { if (active) setProgress(p); })
      .catch(() => { if (active) setFailed(true); });
    return () => { active = false; };
  }, [item, data.api, retry]);
  if (failed) return <Button size="small" onClick={() => setRetry(n => n + 1)}>进度加载失败，重试</Button>;
  return <div style={{ fontSize: 12, paddingInline: 8 }}>
    {statuses[item.status]} {item.targetDateUtc && ' · ' + dayjs(item.targetDateUtc).format('YYYY-MM-DD')}
    {progress && <>
      <div>已完成 {progress.completedTasks} / {progress.totalTasks} · 未结束 {progress.openTasks}</div>
      <Progress size="small" percent={progress.percentComplete} />
    </>}
  </div>;
}

export function TaskNavigator({ readOnly, data, current, onFilter, onApply, onDrop, onCollapse }: Props) {
  const { styles, cx } = useTaskBoardStyles();
  const { message } = App.useApp();
  const { list } = current;
  const [collapsed, setCollapsed] = useState<string[]>([]);
  const [edit, setEdit] = useState<Edit>();
  const [saving, setSaving] = useState(false);
  const run = async (action: () => Promise<unknown>, done?: () => void) => {
    if (readOnly || saving) return;
    setSaving(true);
    try {
      await action();
      done?.();
      setEdit(undefined);
      data.reload();
    } catch (error) {
      const code = (error as { response?: { data?: { code?: string } } })?.response?.data?.code;
      message.error(code?.endsWith('_has_tasks') ? '请先将关联单据移出，再删除。'
        : code === 'task_module_has_children' ? '请先移出子模块，再删除。'
        : code?.endsWith('_duplicate') ? '名称已存在，请换一个名称。'
        : '操作未完成，请检查名称、层级或刷新后重试。');
    } finally { setSaving(false); }
  };
  const heading = (type: Edit['type']) => <div className={styles.navHeading}>
    {titles[type]}
    <Button disabled={readOnly} type="text" size="small" icon={<PlusOutlined />} aria-label={'新建' + titles[type]}
      onClick={() => setEdit({ type })}>{type === 'views' && '保存当前'}</Button>
  </div>;
  const itemKey = (item?: Edit['item']) => item && ('moduleId' in item ? item.moduleId
    : 'milestoneId' in item ? item.milestoneId : 'labelId' in item ? item.labelId : item.viewId);
  const form = (type: Edit['type'], item?: Edit['item']) => edit?.type === type && itemKey(edit.item) === itemKey(item) &&
    <InlineEditor key={JSON.stringify(edit)} edit={edit} data={data} current={current}
      save={run} close={() => setEdit(undefined)} />;
  const tools = (target: Edit, name: string, remove: () => Promise<void>, done?: () => void) =>
    !readOnly && <span className={styles.navTools}>
      {target.type === 'modules' && <Button size="small" type="text" aria-label={'在' + name + '下新建'}
        icon={<PlusOutlined />} onClick={() => setEdit({ type: 'modules', parent: target.item?.moduleId })} />}
      <Button size="small" type="text" aria-label={'编辑' + name} icon={<EditOutlined />} onClick={() => setEdit(target)} />
      <Popconfirm title={'删除「' + name + '」？'} okText="删除" cancelText="取消" onConfirm={() => run(remove, done)}>
        <Button size="small" type="text" aria-label={'删除' + name} icon={<DeleteOutlined />} />
      </Popconfirm>
    </span>;
  const option = (name: React.ReactNode, selected: boolean, click: () => void, drop?: FieldChange) =>
    <button type="button" className={cx(styles.navOption, selected && styles.navSelected)}
      title={typeof name === 'string' ? name : undefined} aria-pressed={selected} onClick={click}
      onDragOver={e => { if (drop && e.dataTransfer.types.includes(dragType)) {
        e.preventDefault(); e.currentTarget.dataset.over = 'yes';
      } }}
      onDragLeave={e => { delete e.currentTarget.dataset.over; }}
      onDrop={e => {
        delete e.currentTarget.dataset.over;
        if (drop && e.dataTransfer.types.includes(dragType)) { e.preventDefault(); onDrop(drop); }
      }}>{name}</button>;
  const moduleTree = (parent?: string, depth = 0): React.ReactNode => data.modules
    .filter(m => (m.parentModuleId ?? undefined) === parent).map(m => {
      const id = m.moduleId;
      const hidden = collapsed.includes(id);
      const hasChildren = data.modules.some(child => child.parentModuleId === id);
      return <React.Fragment key={id}>
        <div className={styles.navRow} style={{ paddingInlineStart: depth * 10 }}>
          {hasChildren ? <Button size="small" type="text" aria-expanded={!hidden} aria-label={'展开或折叠' + m.name}
            icon={<RightOutlined rotate={hidden ? 0 : 90} />} onClick={() =>
              setCollapsed(hidden ? collapsed.filter(key => key !== id) : [...collapsed, id])} /> :
            <FolderOutlined style={{ marginInline: 5 }} />}
          {option(m.name, list.moduleId === id, () => onFilter({ ...list, moduleId: list.moduleId === id ? undefined : id }), { moduleId: id })}
          {tools({ type: 'modules', item: m }, m.name, () => data.api.modules.remove(id),
            () => { if (list.moduleId === id) onFilter({ ...list, moduleId: undefined }); })}
        </div>
        {form('modules', m)}
        {!hidden && hasChildren && moduleTree(id, depth + 1)}
      </React.Fragment>;
    });
  return <aside className={styles.taskNav} aria-label="任务导航" aria-busy={saving}>
    <div className={styles.navHeading}>快捷视图<Button type="text" size="small" onClick={onCollapse}>收起</Button><Button size="small" type="link" onClick={() => onFilter({})}>重置</Button></div>
    {option('就绪可启动', !!list.ready, () => onFilter({ ...list, ready: !list.ready || undefined }))}
    {option('未归类', list.moduleId === null, () => onFilter({ ...list, moduleId: list.moduleId === null ? undefined : null }), { clearModule: true })}
    {heading('modules')}
    {form('modules')}
    {moduleTree()}
    {heading('labels')}
    {form('labels')}
    {data.labels.map(item => {
      const ids = list.labels ?? [];
      const checked = ids.includes(item.labelId);
      const rest = ids.filter(id => id !== item.labelId);
      return <React.Fragment key={item.labelId}>
        <div className={styles.navRow}>
          {option(<Tag color={labelColors[item.colorToken]}>{checked && '✓ '}{item.name}</Tag>, checked,
            () => onFilter({ ...list, labels: checked ? rest : [...ids, item.labelId] }))}
          {tools({ type: 'labels', item }, item.name, () => data.api.labels.remove(item.labelId),
            () => onFilter({ ...list, labels: rest }))}
        </div>
        {form('labels', item)}
      </React.Fragment>;
    })}
    {heading('milestones')}
    {form('milestones')}
    {option('未排期', list.milestoneId === null, () => onFilter({ ...list, milestoneId: list.milestoneId === null ? undefined : null }), { clearMilestone: true })}
    {data.milestones.map(item => {
      const id = item.milestoneId;
      const chosen = id === list.milestoneId;
      return <React.Fragment key={id}>
        <div className={styles.navRow}>
          {option(item.title, chosen, () => onFilter({ ...list, milestoneId: chosen ? undefined : id }), { milestoneId: id })}
          {tools({ type: 'milestones', item }, item.title, () => data.api.milestones.remove(id),
            () => { if (chosen) onFilter({ ...list, milestoneId: undefined }); })}
        </div>
        {form('milestones', item)}
        {chosen && <MilestoneSummary item={item} data={data} />}
      </React.Fragment>;
    })}
    {heading('views')}
    {form('views')}
    {data.views.map(item => <React.Fragment key={item.viewId}>
      <div className={styles.navRow}>
        {option(item.name, false, () => {
          const view = readView(item.filterJson);
          if (view) onApply(view);
          else message.warning('此视图无法恢复，请删除后重新保存。');
        })}
        <Tooltip title="用当前筛选更新此视图">
          <Popconfirm title="覆盖已收藏的筛选条件？" onConfirm={() => run(() =>
            data.api.views.update(item.viewId, { filterJson: JSON.stringify(current) }))}>
            <Button size="small" type="text" aria-label={'更新' + item.name}>更新</Button>
          </Popconfirm>
        </Tooltip>
        {tools({ type: 'views', item }, item.name, () => data.api.views.remove(item.viewId))}
      </div>
      {form('views', item)}
    </React.Fragment>)}
  </aside>;
}
