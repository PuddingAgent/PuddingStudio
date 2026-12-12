import { history, useLocation, useModel } from '@umijs/max';
import AutoDreamStatus from '../chat/components/AutoDreamStatus';
import {
  Select,
  Empty,
  Spin,
  Input,
  Button,
  Alert,
  Modal,
  Form,
  Popconfirm,
  Tooltip,
  Drawer,
  message,
} from 'antd';
import {
  ReloadOutlined,
  SearchOutlined,
  PlusOutlined,
  EditOutlined,
  DeleteOutlined,
  BookOutlined,
  InfoCircleOutlined,
} from '@ant-design/icons';
import React, { useCallback, useEffect, useState } from 'react';
import {
  listWorkspaces,
  listWorkspaceAgents,
  listAgentMemoryLibraries,
  ensureAgentDefaultMemoryLibrary,
  getAgentMemoryLibraryTree,
  getAgentMemoryBookPage,
  searchAgentMemoryLibrary,
  createAgentMemoryTreeNode,
  createAgentMemoryBook,
  updateAgentMemoryBook,
  createAgentMemoryChapter,
  updateAgentMemoryChapter,
  archiveAgentMemoryBook,
  archiveAgentMemoryChapter,
  listAgentMemorySources,
  listAgentMemoryPointers,
  type WorkspaceWithPermDto,
  type WorkspaceAgentDto,
} from '@/services/platform/api';
import type {
  MemoryLibraryTreeNodeDto,
  LibraryRecord,
  MemoryBookPageDto,
  MemorySearchResultDto,
} from './types';
import MemoryPageTree from './components/MemoryPageTree';
import MemoryPageEditor from './components/MemoryPageEditor';
import MemoryInspector from './components/MemoryInspector';
import MemorySearchResults from './components/MemorySearchResults';
import './styles.less';

const countTreeNodes = (nodes: MemoryLibraryTreeNodeDto[]): number =>
  nodes.reduce((total, node) => total + 1 + countTreeNodes(node.children ?? []), 0);

const MemoryLibraryPage: React.FC = () => {
  const { pathname, search } = useLocation();
  const { initialState } = useModel('@@initialState');
  const admin = initialState?.currentUser?.access === 'admin';
  const dream = pathname === '/auto-dream';
  const scope = React.useMemo(() => new URLSearchParams(search), [search]);
  const [attempt, setAttempt] = useState(0);
  const retry = () => setAttempt(x => x + 1);
  const [initializing, setInitializing] = useState(true);
  // ── State ──────────────────────────────────────────────────────
  const [workspaces, setWorkspaces] = useState<WorkspaceWithPermDto[]>([]);
  const [selectedWorkspaceId, setSelectedWorkspaceId] = useState<string>();
  const [agents, setAgents] = useState<WorkspaceAgentDto[]>([]);
  const [selectedAgentId, setSelectedAgentId] = useState<string>();
  const [libraries, setLibraries] = useState<LibraryRecord[]>([]);
  const [selectedLibraryId, setSelectedLibraryId] = useState<string>();
  const [treeData, setTreeData] = useState<MemoryLibraryTreeNodeDto[]>([]);
  const [loading, setLoading] = useState(false);
  const [error, setError] = useState<string | null>(null);
  const [selectedNode, setSelectedNode] = useState<MemoryLibraryTreeNodeDto | null>(null);
  const [bookPage, setBookPage] = useState<MemoryBookPageDto | null>(null);
  const [bookLoading, setBookLoading] = useState(false);
  const [selectedChapterId, setSelectedChapterId] = useState<string>();
  const [inspectorOpen, setInspectorOpen] = useState(false);

  // Search state
  const [searchQuery, setSearchQuery] = useState('');
  const [searchResults, setSearchResults] = useState<MemorySearchResultDto[]>([]);
  const [searchVisible, setSearchVisible] = useState(false);

  // Edit state
  const [newPageModalOpen, setNewPageModalOpen] = useState(false);
  const [newBookModalOpen, setNewBookModalOpen] = useState(false);
  const [editBookModalOpen, setEditBookModalOpen] = useState(false);
  const [newChapterModalOpen, setNewChapterModalOpen] = useState(false);
  const [editLoading, setEditLoading] = useState(false);
  const [newPageForm] = Form.useForm();
  const [newBookForm] = Form.useForm();
  const [editBookForm] = Form.useForm();
  const [newChapterForm] = Form.useForm();

  // Sources & pointers for Inspector
  const [sources, setSources] = useState<any[]>([]);
  const [pointers, setPointers] = useState<{ outgoing: any[]; backlinks: any[] }>({ outgoing: [], backlinks: [] });

  useEffect(() => {
    if (!bookPage?.chapters.length) {
      setSelectedChapterId(undefined);
      return;
    }
    if (!selectedChapterId || !bookPage.chapters.some((chapter) => chapter.chapterId === selectedChapterId)) {
      setSelectedChapterId(bookPage.chapters[0].chapterId);
    }
  }, [bookPage, selectedChapterId]);

  // A response for a previous scope must never replace the selected agent's data.
  useEffect(() => {
    let cancelled = false;
    setInitializing(true);
    setError(null);
    listWorkspaces().then(ws => {
      if (cancelled) return;
      setWorkspaces(ws);
      const preferred = scope.get('workspaceId') ?? 'default';
      setSelectedWorkspaceId(previous => ws.find(w => w.workspaceId === (previous || preferred))?.workspaceId ?? ws[0]?.workspaceId);
    }).catch(() => { if (!cancelled) setError('工作区加载失败，请检查连接后重试。'); })
      .finally(() => { if (!cancelled) setInitializing(false); });
    return () => { cancelled = true; };
  }, [scope,attempt]);

  useEffect(() => {
    if (!selectedWorkspaceId) return;
    let cancelled = false;
    setLoading(true);
    listWorkspaceAgents(selectedWorkspaceId).then(items => {
      if (cancelled) return;
      const available = items.filter(a => a.isEnabled && !a.isFrozen);
      setAgents(available);
      setSelectedAgentId(previous => available.find(a => a.agentId === (previous || scope.get('agentId')))?.agentId ?? available[0]?.agentId);
    }).catch(() => { if (!cancelled) setError('智能体加载失败，请重试。'); })
      .finally(() => { if (!cancelled) setLoading(false); });
    return () => { cancelled = true; };
  }, [selectedWorkspaceId,scope,attempt]);

  useEffect(() => {
    if (dream || !selectedWorkspaceId || !selectedAgentId) return;
    let cancelled = false;
    setLoading(true);
    listAgentMemoryLibraries(selectedWorkspaceId, selectedAgentId).then((libs: LibraryRecord[]) => {
      if (cancelled) return;
      setLibraries(libs);
      setSelectedLibraryId(previous => libs.find(l => l.libraryId === previous)?.libraryId ?? libs[0]?.libraryId);
    }).catch(() => { if (!cancelled) setError('无法加载图书馆，请重试。'); })
      .finally(() => { if (!cancelled) setLoading(false); });
    return () => { cancelled = true; };
  }, [dream,selectedWorkspaceId,selectedAgentId,attempt]);

  useEffect(() => {
    if (dream || !selectedWorkspaceId || !selectedAgentId || !selectedLibraryId) return;
    let cancelled = false;
    setLoading(true);
    getAgentMemoryLibraryTree(selectedWorkspaceId, selectedAgentId, selectedLibraryId).then((nodes: MemoryLibraryTreeNodeDto[]) => {
      if (cancelled) return;
      setTreeData(nodes);
      setSelectedNode(null);
      setBookPage(null);
    }).catch(() => { if (!cancelled) setError('无法读取记忆目录，请重试。'); })
      .finally(() => { if (!cancelled) setLoading(false); });
    return () => { cancelled = true; };
  }, [dream,selectedWorkspaceId,selectedAgentId,selectedLibraryId,attempt]);

  // ── Handlers ──────────────────────────────────────────────────
  const handleWorkspaceChange = useCallback((value: string) => {
    setError(null);
    setSelectedWorkspaceId(value);
    setSelectedAgentId(undefined);
    setAgents([]);
    setLibraries([]);
    setSelectedLibraryId(undefined);
    setSelectedNode(null);
    setBookPage(null);
    setSelectedChapterId(undefined);
    setTreeData([]);
    setSearchVisible(false);
    setSearchResults([]);
    setSearchQuery('');
  }, []);

  const handleAgentChange = useCallback((value: string) => {
    setError(null);
    setSelectedAgentId(value);
    setLibraries([]);
    setSelectedLibraryId(undefined);
    setSelectedNode(null);
    setBookPage(null);
    setSelectedChapterId(undefined);
    setTreeData([]);
    setSources([]);
    setPointers({ outgoing: [], backlinks: [] });
    setSearchVisible(false);
    setSearchResults([]);
    setSearchQuery('');
  }, []);

  const handleLibraryChange = useCallback((value: string) => {
    setSelectedLibraryId(value);
    setSelectedNode(null);
    setBookPage(null);
    setSelectedChapterId(undefined);
    setTreeData([]);
  }, []);

  const handleRefresh = useCallback(() => {
    if (selectedWorkspaceId && selectedAgentId && selectedLibraryId) {
      setLoading(true);
      getAgentMemoryLibraryTree(selectedWorkspaceId, selectedAgentId, selectedLibraryId)
        .then((nodes) => {
          setTreeData(nodes);
          setSelectedNode(null);
          setBookPage(null);
          setSelectedChapterId(undefined);
        })
        .catch(() => setError('刷新失败'))
        .finally(() => setLoading(false));
    }
  }, [selectedWorkspaceId, selectedAgentId, selectedLibraryId]);

  const handleEnsureDefaultLibrary = useCallback(async () => {
    if (!selectedWorkspaceId || !selectedAgentId) return;
    setEditLoading(true);
    try {
      const library = await ensureAgentDefaultMemoryLibrary(selectedWorkspaceId, selectedAgentId);
      setLibraries([library]);
      setSelectedLibraryId(library.libraryId);
      message.success('已创建默认记忆图书馆');
    } catch {
      message.error('创建默认图书馆失败');
    } finally {
      setEditLoading(false);
    }
  }, [selectedWorkspaceId, selectedAgentId]);

  const handleTreeSelect = useCallback((node: MemoryLibraryTreeNodeDto) => {
    setSelectedNode(node);
    setSearchVisible(false);
    setSources([]);
    setPointers({ outgoing: [], backlinks: [] });

    // If node has a mounted Book, load it
    if (node.bookId && selectedWorkspaceId && selectedAgentId) {
      setBookLoading(true);
      getAgentMemoryBookPage(selectedWorkspaceId, selectedAgentId, node.bookId)
        .then(setBookPage)
        .catch(() => setError('无法加载书籍 页'))
        .finally(() => setBookLoading(false));

      // 加载来源引用
      listAgentMemorySources(selectedWorkspaceId, selectedAgentId, 'book', node.bookId)
        .then(setSources)
        .catch(() => {});
      // 加载指针
      listAgentMemoryPointers(selectedWorkspaceId, selectedAgentId, 'book', node.bookId)
        .then(setPointers)
        .catch(() => {});
    } else {
      setBookPage(null);
      setSelectedChapterId(undefined);
      setBookLoading(false);
      if (selectedWorkspaceId && selectedAgentId) {
        // 加载 TreeNode 的来源和指针
        listAgentMemorySources(selectedWorkspaceId, selectedAgentId, 'tree_node', node.id)
          .then(setSources)
          .catch(() => {});
        listAgentMemoryPointers(selectedWorkspaceId, selectedAgentId, 'tree_node', node.id)
          .then(setPointers)
          .catch(() => {});
      }
    }
  }, [selectedWorkspaceId, selectedAgentId]);

  const handleSearch = useCallback((value: string) => {
    setSearchQuery(value);
    if (!value.trim()) {
      setSearchVisible(false);
      setSearchResults([]);
      return;
    }
    if (!selectedWorkspaceId || !selectedAgentId) return;
    setSearchVisible(true);
    searchAgentMemoryLibrary(selectedWorkspaceId, selectedAgentId, value, 20)
      .then(setSearchResults)
      .catch(() => setError('搜索失败'));
  }, [selectedWorkspaceId, selectedAgentId]);

  const handleSearchResultSelect = useCallback((bookId: string, chapterId: string) => {
    if (!selectedWorkspaceId || !selectedAgentId) return;
    setSearchVisible(false);
    setBookLoading(true);
    getAgentMemoryBookPage(selectedWorkspaceId, selectedAgentId, bookId)
      .then((page) => {
        setBookPage(page);
        setSelectedChapterId(chapterId);
        setSelectedNode(null); // clear tree selection when viewing search result
      })
      .catch(() => setError('无法加载搜索结果'))
      .finally(() => setBookLoading(false));
  }, [selectedWorkspaceId, selectedAgentId]);

  // ── Edit handlers ─────────────────────────────────────────────
  const selectedTreeNodeId = selectedNode
    && !selectedNode.bookId
    && selectedNode.type !== 'library'
    && selectedNode.type !== 'system'
    ? selectedNode.id
    : undefined;

  const handleCreatePage = useCallback(async (values: any) => {
    if (!selectedWorkspaceId || !selectedAgentId || !selectedLibraryId) return;
    setEditLoading(true);
    try {
      await createAgentMemoryTreeNode(selectedWorkspaceId, selectedAgentId, {
        libraryId: selectedLibraryId,
        parentNodeId: selectedTreeNodeId,
        name: values.name,
        summary: values.summary,
        nodeType: values.nodeType || 'category',
      });
      message.success('页面已创建');
      setNewPageModalOpen(false);
      newPageForm.resetFields();
      handleRefresh();
    } catch {
      message.error('创建失败');
    } finally {
      setEditLoading(false);
    }
  }, [selectedWorkspaceId, selectedAgentId, selectedLibraryId, selectedTreeNodeId, newPageForm, handleRefresh]);

  const handleCreateBook = useCallback(async (values: any) => {
    if (!selectedWorkspaceId || !selectedAgentId || !selectedLibraryId) return;
    setEditLoading(true);
    try {
      const result = await createAgentMemoryBook(selectedWorkspaceId, selectedAgentId, {
        libraryId: selectedLibraryId,
        nodeId: selectedTreeNodeId,
        title: values.title,
        summary: values.summary,
      });
      message.success('书籍已创建');
      setNewBookModalOpen(false);
      newBookForm.resetFields();
      if (result?.bookId && selectedWorkspaceId) {
        getAgentMemoryBookPage(selectedWorkspaceId, selectedAgentId, result.bookId).then(setBookPage).catch(() => {});
      }
    } catch {
      message.error('创建失败');
    } finally {
      setEditLoading(false);
    }
  }, [selectedWorkspaceId, selectedAgentId, selectedLibraryId, selectedTreeNodeId, newBookForm]);

  const handleEditBook = useCallback(async (values: any) => {
    if (!bookPage || !selectedWorkspaceId || !selectedAgentId) return;
    setEditLoading(true);
    try {
      const result = await updateAgentMemoryBook(selectedWorkspaceId, selectedAgentId, bookPage.bookId, { title: values.title, summary: values.summary });
      setBookPage(result);
      setEditBookModalOpen(false);
      message.success('已更新');
    } catch {
      message.error('更新失败');
    } finally {
      setEditLoading(false);
    }
  }, [bookPage, selectedWorkspaceId, selectedAgentId]);

  const handleCreateChapter = useCallback(async (values: any) => {
    if (!bookPage || !selectedWorkspaceId || !selectedAgentId) return;
    setEditLoading(true);
    try {
      const created = await createAgentMemoryChapter(selectedWorkspaceId, selectedAgentId, {
        bookId: bookPage.bookId,
        title: values.title,
        content: values.content,
        importance: values.importance ?? 0.5,
      });
      message.success('章节已添加');
      setNewChapterModalOpen(false);
      newChapterForm.resetFields();
      const refreshed = await getAgentMemoryBookPage(selectedWorkspaceId, selectedAgentId, bookPage.bookId);
      setBookPage(refreshed);
      if (created?.chapterId) setSelectedChapterId(created.chapterId);
    } catch {
      message.error('添加失败');
    } finally {
      setEditLoading(false);
    }
  }, [bookPage, selectedWorkspaceId, selectedAgentId, newChapterForm]);

  const handleUpdateChapter = useCallback(async (
    chapterId: string,
    values: { title: string; content: string; importance: number },
  ): Promise<boolean> => {
    if (!bookPage || !selectedWorkspaceId || !selectedAgentId) return false;
    setEditLoading(true);
    try {
      await updateAgentMemoryChapter(selectedWorkspaceId, selectedAgentId, chapterId, {
        title: values.title,
        content: values.content,
        importance: values.importance ?? 0.5,
      });
      const refreshed = await getAgentMemoryBookPage(selectedWorkspaceId, selectedAgentId, bookPage.bookId);
      setBookPage(refreshed);
      message.success('章节已更新');
      return true;
    } catch {
      message.error('章节更新失败');
      return false;
    } finally {
      setEditLoading(false);
    }
  }, [bookPage, selectedWorkspaceId, selectedAgentId]);

  const handleArchiveBook = useCallback(async () => {
    if (!bookPage || !selectedWorkspaceId || !selectedAgentId) return;
    try {
      await archiveAgentMemoryBook(selectedWorkspaceId, selectedAgentId, bookPage.bookId);
      message.success('书籍已归档');
      setBookPage(null);
      handleRefresh();
    } catch {
      message.error('归档失败');
    }
  }, [bookPage, selectedWorkspaceId, selectedAgentId, handleRefresh]);

  const handleArchiveChapter = useCallback(async (chapterId: string) => {
    if (!selectedWorkspaceId || !selectedAgentId) return;
    try {
      await archiveAgentMemoryChapter(selectedWorkspaceId, selectedAgentId, chapterId);
      message.success('章节已归档');
      if (bookPage) {
        const refreshed = await getAgentMemoryBookPage(selectedWorkspaceId, selectedAgentId, bookPage.bookId);
        setBookPage(refreshed);
      }
    } catch {
      message.error('归档失败');
    }
  }, [bookPage, selectedWorkspaceId, selectedAgentId]);

  // ── Render ────────────────────────────────────────────────────
  const workspaceOptions = workspaces.map((w) => ({
    label: w.name,
    value: w.workspaceId,
  }));

  const agentOptions = agents.map((a) => ({
    label: a.displayName || a.name,
    value: a.agentId,
  }));

  const treeEmptyDescription = selectedLibraryId
    ? '还没有记忆，点击上方按钮新建页面或书籍。'
    : '请选择或创建图书馆。';
  const treeNodeCount = countTreeNodes(treeData);
  const selectionLabel = selectedNode?.title ?? bookPage?.title;

  return (
    <>

      <div className={dream ? "memory-library-page memory-dream-page" : "memory-library-page"}>

        {/* ── Toolbar ──────────────────────────────────────── */}
        <div className="memory-library-toolbar">
          <div className="memory-library-scope">
            <div className="memory-library-scope-selects">
              <Select
                className="workspace-select"
                aria-label="选择工作区"
                placeholder="选择工作区"
                options={workspaceOptions}
                value={selectedWorkspaceId}
                onChange={handleWorkspaceChange}
              />
              <Select
                className="workspace-select"
                aria-label="选择智能体"
                placeholder="选择智能体"
                options={agentOptions}
                value={selectedAgentId}
                onChange={handleAgentChange}
                disabled={!selectedWorkspaceId || agents.length === 0}
              />
              {!dream && libraries.length > 1 && (
                <Select
                  className="workspace-select"
                  aria-label="选择图书馆"
                  placeholder="选择图书馆"
                  value={selectedLibraryId}
                  onChange={handleLibraryChange}
                  options={libraries.map((l) => ({ label: l.name, value: l.libraryId }))}
                />
              )}
            </div>
            {!dream && <Input.Search
              className="search-input"
              placeholder="搜索当前智能体的记忆"
              value={searchQuery}
              onChange={(e) => setSearchQuery(e.target.value)}
              onSearch={handleSearch}
              allowClear
              enterButton={<SearchOutlined />}
              disabled={!selectedWorkspaceId || !selectedAgentId}
            />}
          </div>
          <div className="memory-library-actions">
            {admin && (
              <Button onClick={() => history.push((dream ? '/memory-library?' : '/auto-dream?') +
                new URLSearchParams({workspaceId: selectedWorkspaceId ?? '', agentId: selectedAgentId ?? ''}).toString())}>
                {dream ? '查看图书馆' : 'AutoDream'}
              </Button>
            )}
            {!dream && <>
            <Tooltip title="刷新目录">
              <Button
                aria-label="刷新目录"
                icon={<ReloadOutlined />}
                onClick={handleRefresh}
                disabled={!selectedLibraryId}
              />
            </Tooltip>
            {selectedWorkspaceId && selectedAgentId && libraries.length === 0 && (
              <Button onClick={handleEnsureDefaultLibrary} loading={editLoading}>
                创建默认图书馆
              </Button>
            )}
            <Button icon={<PlusOutlined />} onClick={() => setNewPageModalOpen(true)} disabled={!selectedLibraryId}>
              新建页面
            </Button>
            <Button type="primary" icon={<PlusOutlined />} onClick={() => setNewBookModalOpen(true)} disabled={!selectedLibraryId}>
              新建书籍
            </Button>
            <Tooltip title={inspectorOpen ? '关闭页面详情' : '打开页面详情'}>
              <Button
                aria-label={inspectorOpen ? '关闭页面详情' : '打开页面详情'}
                icon={<InfoCircleOutlined />}
                onClick={() => setInspectorOpen((open) => !open)}
              />
            </Tooltip>
            </>}
          </div>
        </div>
        {error && <Alert message={error} type="error" showIcon action={<Button onClick={retry}>重试</Button>} />}
        {dream && !admin ? <Empty description="只有管理员可以处理整理建议。"><Button onClick={() => history.push('/memory-library')}>查看图书馆</Button></Empty>
          : initializing || (loading && !selectedAgentId) ? <Spin style={{ padding: 50 }}/>
          : !selectedAgentId || !selectedWorkspaceId ? !error && (
            <Empty description={selectedWorkspaceId ? '当前工作区没有可用的智能体。' : '还没有可用的工作区。'}>
              <Button onClick={() => history.push(selectedWorkspaceId ? '/workspace/' + encodeURIComponent(selectedWorkspaceId) : '/pudding/workspaces')}>管理工作区</Button>
            </Empty>
          ) : dream ? (
            <AutoDreamStatus inline workspaceId={selectedWorkspaceId} agentId={selectedAgentId} />
          ) : <>
        <div className="memory-library-contextbar">
          <div
            className="memory-library-selection"
            title={selectionLabel ?? '未选中节点'}
          >
            <span className="memory-library-selection-label">当前位置</span>
            <span>{selectionLabel ?? '尚未选择记忆页'}</span>
          </div>
          <span className="memory-library-count">{treeNodeCount} 个页面</span>
        </div>

        {/* ── Content: Tree | Editor | Inspector ────────────── */}
        <div className="memory-library-content">
          {/* Left: Page Tree */}
          <div className="memory-page-tree-panel">
            <div className="memory-panel-heading">
              <div className="memory-panel-title">
                <BookOutlined />
                <span>{searchVisible ? '搜索结果' : '记忆页面'}</span>
              </div>
              <span className="memory-panel-count">
                {searchVisible ? searchResults.length : treeNodeCount}
              </span>
            </div>
            <div className="memory-page-tree-scroll">
              {searchVisible ? (
                <MemorySearchResults results={searchResults} onSelect={handleSearchResultSelect} />
              ) : (
                <MemoryPageTree
                  loading={loading}
                  data={treeData}
                  selectedKey={selectedNode?.id}
                  book={bookPage ?? undefined}
                  selectedChapterId={selectedChapterId}
                  onSelect={handleTreeSelect}
                  onSelectChapter={setSelectedChapterId}
                  emptyDescription={treeEmptyDescription}
                />
              )}
            </div>
          </div>

          {/* Center: Page Editor */}
          <div className="memory-page-editor-panel">
            {bookPage && (
              <div className="memory-page-editor-toolbar">
                <Button size="small" icon={<EditOutlined />} onClick={() => {
                  editBookForm.setFieldsValue({ title: bookPage.title, summary: bookPage.summary });
                  setEditBookModalOpen(true);
                }}>编辑书籍</Button>
                <Button size="small" icon={<PlusOutlined />} onClick={() => setNewChapterModalOpen(true)}>
                  新建章节
                </Button>
                <Popconfirm title="归档后将不可见，确认归档？" onConfirm={handleArchiveBook}>
                  <Button size="small" danger icon={<DeleteOutlined />}>归档书籍</Button>
                </Popconfirm>
              </div>
            )}
            <div className="memory-page-editor-scroll">
              <div className="memory-page-editor-content">
                <MemoryPageEditor
                  loading={bookLoading}
                  book={bookPage ?? undefined}
                  nodeTitle={selectedNode?.title}
                  nodeSummary={selectedNode?.summary}
                  nodeType={selectedNode?.type}
                  selectedChapterId={selectedChapterId}
                  onCreateChapter={() => setNewChapterModalOpen(true)}
                  onUpdateChapter={handleUpdateChapter}
                  onArchiveChapter={handleArchiveChapter}
                  saving={editLoading}
                />
              </div>
            </div>
          </div>

        </div>

        <Drawer
          className="memory-inspector-drawer"
          title="页面详情"
          placement="right"
          width={380}
          open={inspectorOpen}
          onClose={() => setInspectorOpen(false)}
          getContainer={false}
          rootStyle={{ position: 'absolute' }}
        >
          <MemoryInspector
            loading={bookLoading}
            book={bookPage ?? undefined}
            nodeTitle={selectedNode?.title}
            nodeType={selectedNode?.type}
            nodeId={selectedNode?.id ?? bookPage?.bookId}
            sources={sources}
            pointers={pointers.outgoing.concat(pointers.backlinks).map((p: any) => ({
              pointerId: p.pointerId,
              targetType: p.targetType,
              targetId: p.targetId,
              label: p.targetLabel,
            }))}
          />
        </Drawer>
        </>}
      </div>

      {/* ── Modals ──────────────────────────────────────────── */}
      <Modal
        title="新建页面"
        open={newPageModalOpen}
        onCancel={() => setNewPageModalOpen(false)}
        onOk={() => newPageForm.submit()}
        confirmLoading={editLoading}
      >
        <Form form={newPageForm} layout="vertical" onFinish={handleCreatePage}>
          <Form.Item name="name" label="名称" rules={[{ required: true }]}>
            <Input placeholder="页面名称" />
          </Form.Item>
          <Form.Item name="summary" label="摘要">
            <Input.TextArea rows={3} placeholder="页面摘要" />
          </Form.Item>
          <Form.Item name="nodeType" label="类型" initialValue="category">
            <Select options={[
              { label: '分类', value: 'category' },
              { label: '主题', value: 'topic' },
              { label: '系统', value: 'system' },
              { label: '书架', value: 'shelf' },
            ]} />
          </Form.Item>
        </Form>
      </Modal>

      <Modal
        title="新建书籍"
        open={newBookModalOpen}
        onCancel={() => setNewBookModalOpen(false)}
        onOk={() => newBookForm.submit()}
        confirmLoading={editLoading}
      >
        <Form form={newBookForm} layout="vertical" onFinish={handleCreateBook}>
          <Form.Item name="title" label="标题" rules={[{ required: true }]}>
            <Input placeholder="书名" />
          </Form.Item>
          <Form.Item name="summary" label="摘要">
            <Input.TextArea rows={3} placeholder="书籍摘要" />
          </Form.Item>
        </Form>
      </Modal>

      <Modal
        title="编辑书籍 信息"
        open={editBookModalOpen}
        onCancel={() => setEditBookModalOpen(false)}
        onOk={() => editBookForm.submit()}
        confirmLoading={editLoading}
      >
        <Form form={editBookForm} layout="vertical" onFinish={handleEditBook}>
          <Form.Item name="title" label="标题" rules={[{ required: true }]}>
            <Input placeholder="书名" />
          </Form.Item>
          <Form.Item name="summary" label="摘要">
            <Input.TextArea rows={3} placeholder="书籍摘要" />
          </Form.Item>
        </Form>
      </Modal>

      <Modal
        title="添加章节"
        open={newChapterModalOpen}
        onCancel={() => setNewChapterModalOpen(false)}
        onOk={() => newChapterForm.submit()}
        confirmLoading={editLoading}
      >
        <Form form={newChapterForm} layout="vertical" onFinish={handleCreateChapter}>
          <Form.Item name="title" label="章节标题" rules={[{ required: true }]}>
            <Input placeholder="章节标题" />
          </Form.Item>
          <Form.Item name="content" label="内容" rules={[{ required: true }]}>
            <Input.TextArea rows={6} placeholder="章节内容" />
          </Form.Item>
          <Form.Item name="importance" label="重要性 (0-1)" initialValue={0.5}>
            <Input type="number" min={0} max={1} step={0.1} />
          </Form.Item>
        </Form>
      </Modal>

    </>
  );
};

const MemoryArea: React.FC = () => {
  const location = useLocation();
  return <MemoryLibraryPage key={location.pathname + location.search} />;
};
export default MemoryArea;
