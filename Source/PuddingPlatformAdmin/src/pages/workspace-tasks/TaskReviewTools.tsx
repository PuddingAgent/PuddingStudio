import React, { useEffect, useMemo, useRef, useState } from 'react';
import { Alert, App, Button, Input, Popconfirm, Select, Space, Tag, Typography } from 'antd';
import { DeleteOutlined, EditOutlined } from '@ant-design/icons';
import { useTaskNumbers } from '@/components/tasks/useTaskNumbers';
import { convertTask, getConvertedFromTask, getTask } from '@/services/platform/api';
import { taskOrganization } from '@/services/platform/taskOrganizationApi';
import type { TaskCheck, TaskDto } from './types';
import { kindNames } from './workbench';

interface ReviewProps {
  workspace: string;
  task: TaskDto;
  onOpen: (task: TaskDto) => void;
  onChanged: (task: TaskDto) => void;
}

export function TaskConversion({ workspace, task, onOpen, onChanged }: ReviewProps) {
  const { message } = App.useApp();
  const [source, setSource] = useState<string>();
  const [failed, setFailed] = useState(false);
  const [revision, retry] = useState(0);
  const [busy, setBusy] = useState(false);
  const mounted = useRef(true);
  useEffect(() => {
    mounted.current = true;
    return () => { mounted.current = false; };
  }, []);
  useEffect(() => {
    if (task.workItemKind !== 'defect' && task.workItemKind !== 'requirement') return;
    let active = true;
    setFailed(false);
    getConvertedFromTask(workspace, task.taskId)
      .then(result => { if (active) setSource(result.sourceTaskId); })
      .catch(() => { if (active) setFailed(true); });
    return () => { active = false; };
  }, [workspace, task.workItemKind, task.taskId, revision]);
  const go = async (id: string) => {
    setBusy(true);
    try {
      const next = await getTask(workspace, id);
      if (mounted.current) onOpen(next);
    } catch { message.error('关联单据打开失败，请刷新后重试。'); }
    finally { setBusy(false); }
  };
  const convert = async (targetKind: 'defect' | 'requirement') => {
    if (busy) return;
    setBusy(true);
    try {
      const result = await convertTask(workspace, task.taskId, { targetKind, expectedVersion: task.version });
      onChanged(result.source);
      if (mounted.current) onOpen(result.target);
    } catch {
      message.error('转化未确认，请刷新后核对问题单和关联单据，再决定是否重试。');
    } finally { setBusy(false); }
  };
  const related = task.convertedToTaskId || source;
  const numberFor = useTaskNumbers(workspace, [related]);
  return <Space wrap size={6}>
    <Tag>{kindNames[task.workItemKind]}</Tag>
    {related && <Button size="small" type="link" loading={busy} onClick={() => void go(related)}>
      {source ? '查看原问题' : '查看转化单据'} {numberFor(related)}
    </Button>}
    {failed && <Button size="small" onClick={() => retry(n => n + 1)}>关联查询失败，重试</Button>}
    {task.workItemKind === 'issue' && (!task.triageState || task.triageState === 'accepted') && !related && task.resolution !== 'converted' &&
      (['defect', 'requirement'] as const).map(kind =>
        <Popconfirm key={kind} title={'新建关联' + kindNames[kind] + '并将此问题标为已转化？'}
          okText="确认转化" cancelText="取消" onConfirm={() => convert(kind)}>
          <Button size="small" disabled={busy}>转{kindNames[kind]}</Button>
        </Popconfirm>)}
  </Space>;
}

const kinds = { manual: '人工验收', auto_test: '自动测试', file_exists: '文件核对',
  command_exit_zero: '命令执行', independent_review: '独立复核' };
const statuses = { pending: '待验收', passed: '通过', failed: '未通过' };

function Evidence({ value }: { value: string }) {
  return /^https?:\/\//i.test(value) ? <a href={value} target="_blank" rel="noreferrer">{value}</a> : <span>{value}</span>;
}

export function TaskChecklist({ workspace, taskId, readOnly }: { workspace: string; taskId: string; readOnly?: boolean }) {
  const { message } = App.useApp();
  const api = useMemo(() => taskOrganization(workspace).checklist(taskId), [workspace, taskId]);
  const [items, setItems] = useState<TaskCheck[]>();
  const [failed, setFailed] = useState(false);
  const [busy, setBusy] = useState(false);
  const [revision, reload] = useState(0);
  const [title, setTitle] = useState('');
  const [checkKind, setKind] = useState<TaskCheck['checkKind']>('manual');
  const [editing, setEditing] = useState<TaskCheck>();
  useEffect(() => {
    let active = true;
    setFailed(false);
    api.list().then(rows => { if (active) setItems(Array.isArray(rows) ? rows : []); })
      .catch(() => { if (active) setFailed(true); });
    return () => { active = false; };
  }, [api, revision]);
  const edit = (item?: TaskCheck) => {
    setTitle(item?.title ?? '');
    setKind(item?.checkKind ?? 'manual');
    setEditing(item);
  };
  const submit = async (write: () => Promise<unknown>, reset = false) => {
    if (busy || readOnly) return;
    setBusy(true);
    try {
      await write();
      if (reset) edit();
      reload(n => n + 1);
    } catch { message.error('清单未能保存，请检查内容或刷新后重试。'); }
    finally { setBusy(false); }
  };
  return <section aria-label="交付验收清单" style={{ display: 'grid', gap: 8, overflowWrap: 'anywhere' }}>
    <Space wrap>
      <Typography.Text strong>交付验收清单</Typography.Text>
      {items && <span>{items.filter(t => t.status === 'passed').length} / {items.length} 项通过</span>}
      {!readOnly && items?.length === 0 && <Button size="small" disabled={busy} onClick={() => void submit(api.defaults)}>使用默认清单</Button>}
      <Button size="small" type="link" onClick={() => reload(n => n + 1)}>刷新清单</Button>
    </Space>
    {failed && <Alert type="warning" message="验收清单暂时不可用" action={<Button onClick={() => reload(n => n + 1)}>重试</Button>} />}
    {items?.map(item => <div key={item.itemId} style={{ borderBottom: '1px solid var(--pudding-chat-border)', paddingBottom: 6 }}>
      <Space wrap size={4}>
        <Tag>{kinds[item.checkKind]}</Tag>
        <strong>{item.title}</strong>
        <Button disabled={readOnly} type="text" size="small" icon={<EditOutlined />} aria-label={'编辑验收项 ' + item.title} onClick={() => edit(item)} />
        <Popconfirm title="删除此验收项？" okText="删除" cancelText="取消"
          onConfirm={() => submit(() => api.remove(item.itemId), editing?.itemId === item.itemId)}>
          <Button disabled={readOnly} size="small" type="text" icon={<DeleteOutlined />} aria-label={'删除验收项 ' + item.title} />
        </Popconfirm>
      </Space>
      {readOnly ? <span>{statuses[item.status]}</span> : <CheckStatus key={JSON.stringify(item)} item={item} busy={busy}
        onSave={values => submit(() => api.setStatus(item.itemId, values))} />}
      {item.evidenceRef && <div>实证 · <Evidence value={item.evidenceRef} /></div>}
      {item.verifiedBy && <div>核验人 · {item.verifiedBy}</div>}
    </div>)}
    {!readOnly && items && <form onSubmit={e => {
      e.preventDefault();
      const body = { title: title.trim(), checkKind };
      if (body.title) void submit(() => editing ? api.update(editing.itemId, body) : api.create(body), true);
    }} style={{ display: 'flex', gap: 6, flexWrap: 'wrap' }}>
      <Input size="small" aria-label="验收项标题" value={title} onChange={e => setTitle(e.target.value)}
        style={{ flex: '1 1 130px' }} placeholder="填写验收项" />
      <Select size="small" aria-label="验证方式" value={checkKind} onChange={setKind}
        options={Object.entries(kinds).map(([value, label]) => ({ value, label }))} />
      <Button size="small" disabled={!title.trim() || busy} htmlType="submit">{editing ? '保存验收项' : '新增验收项'}</Button>
      {editing && <Button size="small" onClick={() => edit()}>取消</Button>}
    </form>}
  </section>;
}

function CheckStatus({ item, busy, onSave }: {
  item: TaskCheck; busy: boolean; onSave: (change: Pick<TaskCheck, 'status' | 'evidenceRef'>) => Promise<void>;
}) {
  const [status, setStatus] = useState(item.status);
  const [evidence, setEvidence] = useState(item.evidenceRef ?? '');
  const changed = status !== item.status || evidence !== (item.evidenceRef ?? '');
  const save = () => onSave({ status, evidenceRef: status === 'pending' ? undefined : evidence.trim() || undefined });
  return <div style={{ display: 'flex', gap: 6, flexWrap: 'wrap', marginTop: 4 }}>
    <Select size="small" aria-label={'验收状态 ' + item.title} value={status} onChange={setStatus}
      options={Object.entries(statuses).map(([value, label]) => ({ value, label }))} />
    {status !== 'pending' && <Input size="small" value={evidence} onChange={e => setEvidence(e.target.value)}
      aria-label={'验收实证 ' + item.title} style={{ flex: '1 1 110px' }} placeholder="报告地址或文件路径" />}
    {changed && (status === 'pending' ?
      <Popconfirm title="重置会清除核验记录和实证，继续吗？" onConfirm={save} okText="重置" cancelText="取消">
        <Button size="small" disabled={busy}>重置验收</Button>
      </Popconfirm> : <Button size="small" disabled={busy} onClick={save}>提交验收</Button>)}
  </div>;
}
