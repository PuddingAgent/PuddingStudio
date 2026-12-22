import { errorContent } from '@/components/RecoveryMessage';
import { StarFilled, StarOutlined } from '@ant-design/icons';
import { request } from '@umijs/max';
import { Alert, Button, Input, Select, Space, Table, Typography } from 'antd';
import * as React from 'react';
const { useEffect, useState } = React;
import { listWorkspaceAgents, listWorkspaces } from '@/services/platform/api';

type Option = { value: string; label: string };
type Skill = { skillId: string; name: string; summary: string; enabled: boolean; starred: boolean };
type Index = { limit: number; skills: Skill[] };

function ResidentList({ base }: { base: string }) {
  const [data, setData] = useState<Index>();
  const [error, setError] = useState('');
  const [query, setQuery] = useState('');
  const [writing, setWriting] = useState('');
  const [revision, refresh] = useState(0);
  useEffect(() => {
    let active = true;
    setError('');
    request<Index>(base, { skipErrorHandler: true })
      .then(value => { if (active) setData(value); })
      .catch(() => { if (active) setError('无法读取技能，请使用管理员账号登录后重试。'); });
    return () => { active = false; };
  }, [base, revision]);
  const count = data?.skills.filter(s => s.starred).length ?? 0;
  const full = !!data && count >= data.limit;
  const filtered = (data?.skills ?? []).filter(s =>
    [s.skillId, s.name, s.summary].join(' ').toLowerCase().includes(query.trim().toLowerCase()))
    .sort((a, b) => Number(b.starred) - Number(a.starred) || a.name.localeCompare(b.name, 'zh'));
  async function toggle(s: Skill) {
    setWriting(s.skillId);
    setError('');
    try {
      const result = await request<Pick<Skill, 'starred'>>(base + '/' + encodeURIComponent(s.skillId), {
        method: 'PUT', data: { starred: !s.starred }, skipErrorHandler: true,
      });
      setData(old => old && ({ ...old, skills: old.skills.map(item =>
        item.skillId === s.skillId ? { ...item, starred: result.starred } : item)
        .filter(item => item.enabled || item.starred) }));
    } catch {
      setError('未能保存星标，技能或常驻名额可能已变化。请刷新后重试。');
    } finally { setWriting(''); }
  }
  return <Space direction="vertical" size="middle" style={{ width: '100%' }}>
    <Typography.Text>已加星 {count} / {data?.limit ?? '…'}。下次对话时自动带上星标技能简介，使用时再读取正文。{full && '名额已满，请先取消一项星标。'}</Typography.Text>
    <Input.Search allowClear value={query} onChange={e => setQuery(e.target.value)}
      placeholder="搜索当前智能体的本机技能" style={{ maxWidth: 420 }} />
    {error && <Alert type="warning" showIcon message={errorContent(error)} action={<Button onClick={() => refresh(x => x + 1)}>刷新</Button>} />}
    <Table<Skill> size="small" rowKey="skillId" loading={!data && !error} dataSource={filtered}
      pagination={{ pageSize: 12, showSizeChanger: false, hideOnSinglePage: true }}
      locale={{ emptyText: query ? <Button onClick={() => setQuery('')}>没有匹配的技能，清除搜索</Button>
        : <Button onClick={() => refresh(x => x + 1)}>暂无可用的本机技能，启用后点此刷新</Button> }}
      columns={[
        { title: '本机技能', render: (_, s) => <><strong>{s.name}</strong>{!s.enabled && '（已停用）'}
          <div><Typography.Text type="secondary">{s.summary}</Typography.Text></div></> },
        { title: '常驻', width: 128, render: (_, s) => <Button size="small"
          aria-label={(s.starred ? '取消星标 ' : '加星 ') + s.name} aria-pressed={s.starred}
          disabled={!!writing || (!s.starred && full)} loading={writing === s.skillId}
          icon={s.starred ? <StarFilled style={{ color: '#c78917' }} /> : <StarOutlined />}
          onClick={() => void toggle(s)}>{s.starred ? '取消星标' : '加星'}</Button> },
      ]} />
  </Space>;
}

export default function ResidentSkillsTab() {
  const [spaces, setSpaces] = useState<Option[]>([]);
  const [agents, setAgents] = useState<Option[]>([]);
  const [space, setSpace] = useState('');
  const [agent, setAgent] = useState('');
  const [error, setError] = useState('');
  const [retry, refresh] = useState(0);
  useEffect(() => {
    let active = true;
    setError('');
    listWorkspaces({ skipErrorHandler: true }).then(rows => {
      if (!active) return;
      setSpaces(rows.map(w => ({ value: w.workspaceId, label: w.name })));
      setSpace(prev => rows.some(w => w.workspaceId === prev) ? prev : rows[0]?.workspaceId ?? '');
      if (!rows.length) setError('暂无可用工作区，请先创建或加入工作区。');
    }).catch(() => { if (active) setError('工作区读取失败，请重试。'); });
    return () => { active = false; };
  }, [retry]);
  useEffect(() => {
    if (!space) return;
    const controller = new AbortController();
    setAgents([]); setAgent(''); setError('');
    listWorkspaceAgents(space, { signal: controller.signal, skipErrorHandler: true }).then(rows => {
      if (controller.signal.aborted) return;
      const local = rows.filter(a => !a.cliInstallationId);
      setAgents(local.map(a => ({ value: a.agentId, label: a.displayName || a.name })));
      setAgent(local[0]?.agentId ?? '');
      if (!local.length) setError('此工作区没有本机智能体，请切换工作区或添加智能体。');
    }).catch(() => { if (!controller.signal.aborted) setError('智能体列表读取失败，请重试。'); });
    return () => controller.abort();
  }, [space, retry]);
  const base = '/api/admin/resident-skills/' + encodeURIComponent(space) + '/' + encodeURIComponent(agent);
  return <Space direction="vertical" size="middle" style={{ width: '100%' }}>
    <Space wrap>
      <Select aria-label="工作区" placeholder="工作区" options={spaces} value={space || undefined}
        onChange={v => { setAgent(''); setSpace(v); }} style={{ width: 220 }} />
      <Select aria-label="智能体" placeholder="智能体" options={agents} value={agent || undefined}
        onChange={setAgent} style={{ width: 220 }} showSearch optionFilterProp="label" />
    </Space>
    {error && <Alert type="info" message={errorContent(error)} action={<Button onClick={() => refresh(v => v + 1)}>刷新</Button>} />}
    {space && agent && <ResidentList key={base} base={base} />}
  </Space>;
}
