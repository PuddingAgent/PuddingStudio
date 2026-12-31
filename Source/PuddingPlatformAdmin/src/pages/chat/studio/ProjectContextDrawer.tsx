import { request } from '@umijs/max';
import { Alert, AutoComplete, Button, Drawer, Input, Modal, Popconfirm, Space, Spin, Tag, Typography } from 'antd';
import React, { useEffect, useState } from 'react';
import { findFiles } from '@/components/GlobalSearch/workspaceSearch';
import { getWorkspace } from '@/services/domains/workspaces';

const fields = [
  ['introduction', '项目简介', '一句话说明项目解决什么问题', 400],
  ['milestone', '当前阶段目标', '本阶段要交付什么', 400],
  ['stack', '技术栈', '语言、框架与工具', 300],
  ['commands', '常用命令', '构建和测试命令，每行一条', 1200],
  ['restrictions', '项目红线', '必须遵守的限制、禁止修改的目录等', 1200],
] as const;
type Source = { path: string; archived: boolean };
type Profile = Partial<Record<typeof fields[number][0], string>> & { sources?: Source[]; version: number };
type Snapshot = {
  profile: Profile;
  documents: { path: string; state: 'active' | 'archived' | 'unavailable'; summary?: string; revision?: string }[];
};

export default function ProjectContextDrawer({ workspaceId, onClose }: { workspaceId: string; onClose: () => void }) {
  const [modal, modalContext] = Modal.useModal();
  const url = '/api/workspaces/' + encodeURIComponent(workspaceId) + '/project-context';
  const [snapshot, setSnapshot] = useState<Snapshot>();
  const [profile, setProfile] = useState<Profile>();
  const [editable, setEditable] = useState(false);
  const [reload, refresh] = useState(0);
  const [busy, setBusy] = useState(true);
  const [failure, setFailure] = useState('');
  const [query, setQuery] = useState('');
  const [options, setOptions] = useState<{ value: string }[]>([]);
  const [searchFailed, reportSearch] = useState(false);
  const [saved, markSaved] = useState(false);
  const dirty = profile !== snapshot?.profile;
  const sources = profile?.sources || [];
  useEffect(() => {
    let active = true;
    setBusy(true);
    setFailure('');
    Promise.all([request<Snapshot>(url, { skipErrorHandler: true }), getWorkspace(workspaceId)])
      .then(([data, ws]) => {
        if (!active) return;
        setEditable(!ws.isFrozen && ['Admin', 'Manage'].includes(ws.currentUserAccessLevel || ''));
        setSnapshot(data);
        setProfile(data.profile);
        markSaved(false);
      })
      .catch(() => { if (active) setFailure('暂时无法读取项目资料，请检查连接后重试。'); })
      .finally(() => { if (active) setBusy(false); });
    return () => { active = false; };
  }, [reload, url, workspaceId]);

  useEffect(() => {
    setOptions([]);
    reportSearch(false);
    if (!query.trim()) return;
    const controller = new AbortController();
    const timer = window.setTimeout(() => {
      findFiles(workspaceId, query.trim(), controller.signal).then(({ items }) => {
        if (!controller.signal.aborted)
          setOptions(items.filter(x => /\.md$/i.test(x.path)).map(x => ({ value: x.path })));
      }).catch(() => { if (!controller.signal.aborted) reportSearch(true); });
    }, 250);
    return () => { window.clearTimeout(timer); controller.abort(); };
  }, [workspaceId, query]);

  function change(next: Partial<Profile>) {
    if (!profile || !editable || busy) return;
    setProfile({ ...profile, ...next });
    markSaved(false);
    setFailure('');
  }
  function add() {
    const path = query.trim().replaceAll('\\', '/');
    if (!path || !/\.md$/i.test(path) || /(^|\/)\.|^\/|[:*?"<>|]/.test(path))
      return setFailure('请输入项目内的 Markdown 文件路径，例如 Docs/README.md。');
    if (sources.some(s => s.path.toLowerCase() === path.toLowerCase()))
      return setFailure('该文档已在列表中，可直接切换生效状态。');
    change({ sources: [...sources, { path, archived: false }] });
    setQuery('');
  }
  async function save() {
    if (!profile || busy || !editable) return;
    setBusy(true);
    setFailure('');
    try {
      const data = await request<Snapshot>(url, { method: 'PUT', data: profile, skipErrorHandler: true });
      setSnapshot(data);
      setProfile(data.profile);
      markSaved(true);
    } catch (error) {
      const response = (error as { response?: { status?: number; data?: { message?: string } } }).response;
      setFailure(response?.status === 409 ? '其他人已更新项目资料。请先保留你的改动，再重新加载。'
        : response?.status === 403 ? '只有工作区管理员能修改项目资料，请重新加载查看当前权限。'
        : response?.status === 400 ? response.data?.message || '请检查文档路径，移除无法读取的文档后重试。'
        : '保存未确认。请检查连接，重试或重新加载。');
    } finally { setBusy(false); }
  }
  const refreshButton = <Button disabled={busy} onClick={dirty ? undefined : () => refresh(n => n + 1)}>重新加载</Button>;
  return (
    <Drawer open width="min(590px, 100vw)" title="项目上下文" onClose={() => {
      if (!dirty) onClose();
      else modal.confirm({ title: '有改动尚未保存，确认放弃吗？', okText: '放弃改动', cancelText: '继续编辑', onOk: onClose });
    }}
      maskClosable={!dirty && !busy} closable={!busy} keyboard={!dirty && !busy}
      footer={<Space wrap>
        {editable && <Button type="primary" loading={busy} onClick={save}>保存项目资料</Button>}
        {dirty ? <Popconfirm title="放弃未保存的改动并重新加载？" onConfirm={() => refresh(n => n + 1)}>
          {refreshButton}
        </Popconfirm> : refreshButton}
        {saved && <span role="status">已保存，新派单将使用最新资料。</span>}
      </Space>}>
      {modalContext}
      <Spin spinning={busy}>
        <div style={{ display: 'grid', gap: 16 }}>
          {failure && <Alert type="warning" showIcon message={failure}
            action={<Button onClick={() => setFailure('')}>返回检查</Button>} />}
          {profile && <>
            <Typography.Text type="secondary">
              {editable ? '智能体开工时会收到项目资料、生效文档摘要、任务要求与前置交付。请勿填写密钥。'
                : '项目资料由工作区管理员维护。以下内容供开工时参考。'}
            </Typography.Text>
            {fields.map(([key, title, placeholder, maxLength]) => (
              <label key={key} style={{ display: 'grid', gap: 5 }}>
                <strong>{title}</strong>
                <Input.TextArea aria-label={title} value={profile[key] || ''} readOnly={!editable || busy}
                  autoSize={{ minRows: 1, maxRows: 6 }} placeholder={editable ? placeholder : '暂未填写'}
                  maxLength={maxLength} onChange={e => change({ [key]: e.target.value })} />
              </label>
            ))}
            <div>
              <strong>权威文档</strong>
              <p>只使用生效版本。每次派单重新读取，已归档文档、草稿和失效路径自动跳过。</p>
              {editable && sources.length < 12 && <Space.Compact block>
                <AutoComplete aria-label="搜索项目文档" placeholder="搜索文件名或输入项目相对路径"
                  style={{ flex: 1 }} value={query} options={options} disabled={busy} onChange={setQuery} />
                <Button onClick={add} disabled={busy}>添加文档</Button>
              </Space.Compact>}
              {searchFailed && <Typography.Text type="secondary">搜索暂不可用，可直接填写相对路径后添加。</Typography.Text>}
              {!sources.length && !editable && <p>尚未绑定文档，请联系工作区管理员添加。</p>}
            </div>
            {sources.map((source, index) => {
              const info = snapshot?.documents.find(d => d.path === source.path);
              const previous = snapshot?.profile.sources?.find(d => d.path === source.path);
              const state = source.archived ? 'archived' : previous?.archived ? undefined : info?.state;
              return <section key={source.path} style={{ overflowWrap: 'anywhere' }}>
                <Tag color={state === 'active' ? 'green' : state === 'unavailable' ? 'orange' : 'default'}>
                  {state === 'archived' ? '已归档或已停用' : state === 'active' ? '生效中' : state === 'unavailable' ? '无法读取' : '待保存核对'}
                </Tag>
                <strong>{source.path}</strong>
                {state === 'active' && <p>{info?.summary} <code>{info?.revision}</code></p>}
                {editable && <Space>
                  <Button size="small" disabled={busy} onClick={() => change({ sources: sources.map((s, i) =>
                    i === index ? { ...s, archived: !s.archived } : s) })}>
                    {source.archived ? '重新启用' : '归档'}
                  </Button>
                  <Button size="small" type="link" disabled={busy}
                    onClick={() => change({ sources: sources.filter(s => s !== source) })}>移除绑定</Button>
                </Space>}
              </section>;
            })}
          </>}
        </div>
      </Spin>
    </Drawer>
  );
}
