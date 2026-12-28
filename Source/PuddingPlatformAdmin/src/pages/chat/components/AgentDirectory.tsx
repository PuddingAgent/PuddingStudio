import {
  DownOutlined, FolderOpenOutlined, FolderOutlined, MoreOutlined, PlusOutlined, RightOutlined,
} from '@ant-design/icons';
import { Button, Dropdown, Input, Modal, Select } from 'antd';
import React, { useEffect, useState } from 'react';
import {
  deleteAgentFolder, listAgentFolders, moveAgentToFolder, saveAgentFolder,
  type AgentFolder, type WorkspaceAgentDto,
} from '@/services/platform/api';
import { getAgentName } from '../hooks/useChatState';
import { useSidebarStyles } from '../styles/sidebar.styles';
import { directoryTree, folderOptions } from './agentDirectoryTree';

interface DirectoryProps {
  workspaceId?: string;
  sidebarOpen: boolean;
  readOnly: boolean;
  agents: WorkspaceAgentDto[];
  onCreateAgent?: () => void;
  onAgentUpdated?: (agent: WorkspaceAgentDto) => void;
  shareButton?: React.ReactNode;
  children: (agent: WorkspaceAgentDto, move?: () => void) => React.ReactNode;
}

type Edit =
  | { kind: 'create' | 'child'; parentId?: string }
  | { kind: 'rename' | 'move' | 'delete'; folder: AgentFolder }
  | { kind: 'agent'; agent: WorkspaceAgentDto };

const titles = {
  create: '新建目录', child: '新建子目录', rename: '重命名目录',
  move: '移动目录', delete: '删除目录', agent: '移到目录',
};

// Drag payload MIME types; ROOT_DROP marks the section header (ungrouped root).
const AGENT_DRAG = 'application/x-pudding-agent';
const FOLDER_DRAG = 'application/x-pudding-folder';
const ROOT_DROP = 'root';

function collapsedIds(key: string): Set<string> {
  try {
    const raw = JSON.parse(localStorage.getItem(key) ?? '[]');
    if (Array.isArray(raw)) return new Set(raw.filter(id => typeof id === 'string'));
  } catch { /* Storage may be disabled. */ }
  return new Set();
}

function saveError(error: unknown) {
  const response = (error as { response?: { status?: number; data?: { message?: string } } })?.response;
  if (response?.status === 404) return '目录或智能体已变更，或你没有操作权限。请刷新后重试。';
  if (response?.status === 403) return '当前账号无法修改目录，请联系工作区管理员。';
  if ((response?.status === 400 || response?.status === 409) && response.data?.message) {
    return response.data.message;
  }
  return '暂时无法保存，请检查网络后重试。';
}

// SessionSidebar keys this component by workspace so dialogs, requests and
// local collapse preferences never carry over when switching workspaces.
export default function AgentDirectory({
  workspaceId, sidebarOpen, readOnly, agents, onCreateAgent, onAgentUpdated, shareButton, children,
}: DirectoryProps) {
  const { styles } = useSidebarStyles();
  const storageKey = 'pudding.collapsedAgentFolders.' + workspaceId;
  const [collapsed, setCollapsed] = useState(() => collapsedIds(storageKey));
  const [folders, setFolders] = useState<AgentFolder[]>([]);
  const [loadFailed, setLoadFailed] = useState(false);
  const [revision, setRevision] = useState(0);
  const [edit, setEdit] = useState<Edit>();
  const [name, setName] = useState('');
  const [destination, setDestination] = useState('');
  const [error, setError] = useState('');
  const [saving, setSaving] = useState(false);
  const active = React.useRef(false);
  const [ready, setReady] = useState(false);
  const [notice, setNotice] = useState('');
  const [dropTarget, setDropTarget] = useState('');
  const drag = React.useRef<{ kind: 'agent' | 'folder'; id: string } | undefined>(undefined);

  useEffect(() => {
    if (!workspaceId) return;
    active.current = true;
    const request = new AbortController();
    setLoadFailed(false);
    setReady(false);
    listAgentFolders(workspaceId, request.signal).then(items => {
      if (request.signal.aborted) return;
      if (!Array.isArray(items)) return setLoadFailed(true);
      setFolders(items);
      setReady(true);
    }).catch(() => {
      if (!request.signal.aborted) setLoadFailed(true);
    });
    return () => {
      request.abort();
      active.current = false;
    };
  }, [workspaceId, revision]);

  const { ordered, index, ungrouped } = directoryTree(folders, agents);
  const canEdit = !!workspaceId && ready && !readOnly;
  const persist = (next: Set<string>) => {
    setCollapsed(next);
    try { localStorage.setItem(storageKey, JSON.stringify([...next])); } catch { /* In-memory only. */ }
  };
  const open = (action: Edit) => {
    setNotice('');
    setEdit(action);
    setError('');
    setName('folder' in action ? action.folder.name : '');
    setDestination(('folder' in action ? action.folder.parentId :
      'agent' in action ? action.agent.folderId : action.parentId) ?? '');
  };
  const save = async () => {
    if (!workspaceId || !canEdit || !edit || saving) return;
    if (edit.kind === 'child' && !destination) return setError('请选择上级目录。');
    if (edit.kind !== 'agent' && edit.kind !== 'delete' && !name.trim()) return setError('请输入目录名称。');
    setSaving(true);
    setError('');
    try {
      const next = new Set(collapsed);
      if (edit.kind === 'agent') {
        const agent = agents.find(a => a.agentId === edit.agent.agentId);
        if (!agent) return setError('智能体已移除，请关闭窗口后重新选择。');
        await moveAgentToFolder(workspaceId, agent.agentId, destination || null);
        if (!active.current) return;
        onAgentUpdated?.({ ...agent, folderId: destination || null });
      } else {
        if (edit.kind === 'delete') {
          await deleteAgentFolder(workspaceId, edit.folder.id);
          next.delete(edit.folder.id);
        } else {
          const original = 'folder' in edit ? edit.folder : undefined;
          await saveAgentFolder(workspaceId, original?.id, {
            name: name.trim(), parentId: destination || null, sortOrder: original?.sortOrder ?? 0,
          });
        }
        if (!active.current) return;
        setRevision(n => n + 1);
      }
      if (edit.kind !== 'delete' && edit.kind !== 'rename') {
        for (let id = destination; id; id = index.get(id)?.folder.parentId ?? '') next.delete(id);
      }
      persist(next);
      setEdit(undefined);
    } catch (e) {
      setError(saveError(e));
    } finally {
      setSaving(false);
    }
  };

  const folderMenu = (folder: AgentFolder) => ({
    items: [
      { key: 'child', label: '新建子目录', onClick: () => open({ kind: 'child', parentId: folder.id }) },
      { key: 'rename', label: '重命名', onClick: () => open({ kind: 'rename', folder }) },
      { key: 'move', label: '移动目录', onClick: () => open({ kind: 'move', folder }) },
      { key: 'delete', label: '删除目录', danger: true, onClick: () => open({ kind: 'delete', folder }) },
    ],
  });

  const expandAncestors = (folderId: string | null) => {
    const next = new Set(collapsed);
    for (let id = folderId; id; id = index.get(id)?.folder.parentId ?? '') next.delete(id);
    persist(next);
  };

  const insideSubtree = (childId: string, folderId: string) => {
    for (let id: string | undefined = childId; id; id = index.get(id)?.folder.parentId ?? '') {
      if (id === folderId) return true;
    }
    return false;
  };

  const startDrag = (e: React.DragEvent, kind: 'agent' | 'folder', id: string) => {
    if (!canEdit) return;
    drag.current = { kind, id };
    setNotice('');
    if (e.dataTransfer) {
      e.dataTransfer.setData(kind === 'agent' ? AGENT_DRAG : FOLDER_DRAG, id);
      e.dataTransfer.effectAllowed = 'move';
    }
  };

  const endDrag = () => {
    drag.current = undefined;
    setDropTarget('');
  };

  const acceptsDrop = (e: React.DragEvent, target: string) => {
    const types: readonly string[] = e.dataTransfer?.types ?? [];
    const kind = types.includes(AGENT_DRAG) ? 'agent' : types.includes(FOLDER_DRAG) ? 'folder' : '';
    if (!canEdit || !kind) return false;
    const source = drag.current;
    if (kind === 'folder' && source?.kind === 'folder') {
      if (source.id === target || (target !== ROOT_DROP && insideSubtree(target, source.id))) return false;
    }
    return true;
  };

  const dragOver = (e: React.DragEvent, target: string) => {
    if (!acceptsDrop(e, target)) return;
    e.preventDefault();
    e.stopPropagation();
    if (e.dataTransfer) e.dataTransfer.dropEffect = 'move';
    if (dropTarget !== target) setDropTarget(target);
  };

  const dragLeave = (e: React.DragEvent, target: string) => {
    if (e.currentTarget.contains(e.relatedTarget as Node | null)) return;
    setDropTarget(old => (old === target ? '' : old));
  };

  const dropOn = (e: React.DragEvent, target: string) => {
    if (!acceptsDrop(e, target)) return;
    e.preventDefault();
    e.stopPropagation();
    const source = drag.current;
    drag.current = undefined;
    setDropTarget('');
    if (!source || !workspaceId) return;
    const folderId = target === ROOT_DROP ? null : target;
    void (async () => {
      try {
        if (source.kind === 'agent') {
          const agent = agents.find(a => a.agentId === source.id);
          if (!agent || (agent.folderId ?? null) === folderId) return;
          await moveAgentToFolder(workspaceId, agent.agentId, folderId);
          if (!active.current) return;
          onAgentUpdated?.({ ...agent, folderId });
        } else {
          const node = index.get(source.id);
          if (!node || (node.folder.parentId ?? null) === folderId) return;
          await saveAgentFolder(workspaceId, source.id, {
            name: node.folder.name, parentId: folderId, sortOrder: node.folder.sortOrder,
          });
          if (!active.current) return;
          setRevision(n => n + 1);
        }
        expandAncestors(folderId);
      } catch (error) {
        if (active.current) setNotice(saveError(error));
      }
    })();
  };

  const renderAgent = (agent: WorkspaceAgentDto) => children(agent,
    canEdit && sidebarOpen && folders.length > 0
      ? () => open({ kind: 'agent', agent }) : undefined);
  const rows: React.ReactNode[] = [];
  let hiddenBelow = Infinity;
  if (sidebarOpen) {
    for (const { folder, count, depth, members } of ordered) {
      if (depth > hiddenBelow) continue;
      const expanded = !collapsed.has(folder.id);
      hiddenBelow = expanded ? Infinity : depth;
      const folderRow = (
        <div className={styles.directoryRow}
          data-drop={dropTarget === folder.id ? 'true' : undefined}
          style={{ paddingInlineStart: Math.min(depth * 10, 40) }}
          draggable={canEdit}
          onDragStart={canEdit ? e => startDrag(e, 'folder', folder.id) : undefined}
          onDragEnd={canEdit ? endDrag : undefined}
          onDragOver={canEdit ? e => dragOver(e, folder.id) : undefined}
          onDragLeave={canEdit ? e => dragLeave(e, folder.id) : undefined}
          onDrop={canEdit ? e => dropOn(e, folder.id) : undefined}>
          <button type="button" title={folder.name} aria-expanded={expanded}
            aria-label={folder.name + '，' + count + ' 个智能体'}
            onClick={() => {
              const next = new Set(collapsed);
              if (expanded) next.add(folder.id);
              else next.delete(folder.id);
              persist(next);
            }}>
            {expanded ? <DownOutlined /> : <RightOutlined />}
            {expanded ? <FolderOpenOutlined /> : <FolderOutlined />}
            {depth >= 4 && <small title={`第 ${depth + 1} 层`}>{depth + 1}层</small>}
            <span className={styles.agentContactName}>{folder.name}</span>
            <span>{count}</span>
          </button>
          {canEdit && <Dropdown trigger={['click']} menu={folderMenu(folder)}>
            <Button type="text" size="small" icon={<MoreOutlined />} aria-label={folder.name + ' 的目录操作'} />
          </Dropdown>}
        </div>
      );
      // 目录行支持右键菜单，与行尾“⋮”按钮共用同一组目录操作。
      rows.push(canEdit
        ? <Dropdown key={'folder:' + folder.id} trigger={['contextMenu']} menu={folderMenu(folder)}>{folderRow}</Dropdown>
        : <React.Fragment key={'folder:' + folder.id}>{folderRow}</React.Fragment>);
      if (expanded) {
        for (const agent of members) {
          rows.push(<div key={agent.agentId} className={styles.nestedAgent}
            style={{ paddingInlineStart: Math.min((depth + 1) * 10, 40) }}
            draggable={canEdit}
            onDragStart={canEdit ? e => startDrag(e, 'agent', agent.agentId) : undefined}
            onDragEnd={canEdit ? endDrag : undefined}>
            {renderAgent(agent)}
          </div>);
        }
      }
    }
  }

  return <>
    <div className="ps-section"
      title={canEdit ? '把智能体或目录拖到这里可移出目录（根目录）' : undefined}
      data-drop={dropTarget === ROOT_DROP ? 'true' : undefined}
      onDragOver={canEdit ? e => dragOver(e, ROOT_DROP) : undefined}
      onDragLeave={canEdit ? e => dragLeave(e, ROOT_DROP) : undefined}
      onDrop={canEdit ? e => dropOn(e, ROOT_DROP) : undefined}>
      <span>智能体</span>
      <span style={{ display: 'inline-flex', alignItems: 'center', gap: 2 }}>
        {shareButton}
        {workspaceId && !readOnly ? (
          <Dropdown trigger={['click']} menu={{ items: [
            ...(onCreateAgent ? [{ key: 'agent', label: '新建智能体', onClick: onCreateAgent }] : []),
            { key: 'create', label: '新建目录', disabled: !ready, onClick: () => open({ kind: 'create' }) },
            ...(folders.length ? [{ key: 'child', label: '新建子目录', disabled: !ready,
              onClick: () => open({ kind: 'child' }) }] : []),
          ] }}>
            <Button type="text" icon={<PlusOutlined />} aria-label="新建智能体或目录" title="新建智能体或目录" />
          </Dropdown>
        ) : (
          <Button type="text" icon={<PlusOutlined />} disabled={!onCreateAgent || readOnly}
            aria-label="新建智能体" title={readOnly ? '当前账号对该工作空间仅有只读权限' : '新建智能体'}
            onClick={onCreateAgent} />
        )}
      </span>
    </div>
    {sidebarOpen && loadFailed && <div role="alert" className={styles.sidebarEmptyInline}>
      目录加载失败<Button type="link" size="small" onClick={() => setRevision(n => n + 1)}>重试</Button>
    </div>}
    {notice && <div role="alert" className={styles.sidebarEmptyInline}>{notice}</div>}
    {rows}
    {(sidebarOpen ? ungrouped : agents).map(agent => sidebarOpen ? (
      <div key={agent.agentId} draggable={canEdit}
        onDragStart={canEdit ? e => startDrag(e, 'agent', agent.agentId) : undefined}
        onDragEnd={canEdit ? endDrag : undefined}>
        {renderAgent(agent)}
      </div>
    ) : renderAgent(agent))}
    {edit && canEdit && <Modal open title={titles[edit.kind]} onCancel={() => setEdit(undefined)}
      okText={edit.kind === 'delete' ? '删除' : '保存'} okButtonProps={{ danger: edit.kind === 'delete' }}
      confirmLoading={saving} onOk={save} cancelText="取消" closable={!saving} maskClosable={!saving}
      cancelButtonProps={{ disabled: saving }} keyboard={!saving}>
      {edit.kind === 'delete' && <p>删除「{edit.folder.name}」？只能删除空目录，请先移出智能体和子目录。</p>}
      {edit.kind === 'agent' && <p>将「{getAgentName(edit.agent)}」移到</p>}
      {edit.kind === 'move' && <p>将「{edit.folder.name}」移到</p>}
      {['create', 'child', 'rename'].includes(edit.kind) && <Input autoFocus aria-label="目录名称"
        placeholder="输入目录名称" value={name} maxLength={80} onChange={e => setName(e.target.value)}
        onPressEnter={event => { if (!event.nativeEvent.isComposing) void save(); }} />}
      {['child', 'move', 'agent'].includes(edit.kind) && <Select
        aria-label="上级目录" style={{ width: '100%', marginTop: 12 }} showSearch optionFilterProp="label"
        value={edit.kind === 'child' && !destination ? undefined : destination}
        placeholder="选择上级目录" onChange={setDestination}
        options={[
          ...(edit.kind === 'child' ? [] : [{ value: '', label: '根目录（未分组）' }]),
          ...folderOptions(ordered, edit.kind === 'move' ? edit.folder.id : undefined),
        ]} />}
      {error && <div role="alert" style={{ marginTop: 12 }}>{error}</div>}
    </Modal>}
  </>;
}
