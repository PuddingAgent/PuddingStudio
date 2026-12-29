import React, { useMemo, useRef, useState } from 'react';
import { FullscreenOutlined } from '@ant-design/icons';
import { Alert, App, Button, Checkbox, Empty, Select, Space, Spin, Tag, theme } from 'antd';
import {
  Background, ControlButton, Controls, getNodesBounds, getViewportForBounds, Handle, MarkerType, Position, ReactFlow,
  type Connection, type Edge, type Node, type NodeProps, type ReactFlowInstance,
} from '@xyflow/react';
import '@xyflow/react/dist/style.css';
import type { TaskDto } from './types';
import { DefectBadges, formatTaskDisplayKey, taskTitleWithNumber } from '@/components/tasks/taskDisplay';
import { stageKeys, stageNames } from '@/components/tasks/stageShared';
import { reachable, useTaskDag } from '@/components/tasks/useTaskDag';
import { dependencyError, taskDagApi, type DagNodeState } from '@/services/taskDagApi';
import { cardHeight, cardWidth, taskDagLayout, type Vertex } from './taskDagLayout';

const states: Record<DagNodeState, [string, string]> = {
  ready: ['就绪', 'green'], running: ['运行中', 'blue'], waiting_dependency: ['等前置', 'gold'],
  waiting_resource: ['等资源', 'purple'], waiting_human: ['人工审批', 'cyan'],
  dependency_broken: ['前置断链', 'red'], completed: ['已完成', 'default'], terminal_other: ['已终止', 'default'],
};

type FlowNode = Node<
  Vertex & {
    agent?: string;
    displayKey?: string;
    workItemKind?: TaskDto['workItemKind'];
    defectSeverity?: TaskDto['defectSeverity'];
    toggle: () => void;
  },
  'task'
>;
const truncate: React.CSSProperties = { overflow: 'hidden', textOverflow: 'ellipsis', whiteSpace: 'nowrap' };
const handleSize = 12;
const minFitZoom = 0.5;
const maxZoom = 2;

// React Flow mounts even off-screen nodes to measure missing handles. Both card shapes are fixed.
function nodeGeometry(width: number, height: number): Pick<FlowNode, 'width' | 'height' | 'handles'> {
  const handle = { width: handleSize, height: handleSize, y: (height - handleSize) / 2 };
  return {
    width, height,
    handles: [
      { ...handle, type: 'target', position: Position.Left, x: -handleSize / 2 },
      { ...handle, type: 'source', position: Position.Right, x: width - handleSize / 2 },
    ],
  };
}
const taskGeometry = nodeGeometry(cardWidth, cardHeight);
const virtualGeometry = nodeGeometry(138, 52);

function fitViewport(nodes: FlowNode[], width: number, height: number, selected?: string) {
  const view = getViewportForBounds(getNodesBounds(nodes), width, height, 0, maxZoom, 0.1);
  if (view.zoom >= minFitZoom) return view;

  // Each wave starts on the same top row. Ignore virtual nodes when choosing a task.
  const anchor = nodes.find(n => n.id === selected)
    ?? nodes.find(n => n.data.task?.dagState === 'running' || n.data.task?.status === 'InProgress')
    ?? nodes.find(n => n.data.task);
  if (!anchor) return view;
  // A 15px task title remains 12px when we have to show only part of the graph.
  const zoom = 0.8;
  return {
    zoom,
    x: width / 2 - (anchor.position.x + cardWidth / 2) * zoom,
    y: height / 2 - (anchor.position.y + cardHeight / 2) * zoom,
  };
}

function DagNode({
  data: { task, label, agent, displayKey, workItemKind, defectSeverity, group, toggle },
  isConnectable,
}: NodeProps<FlowNode>) {
  const { token } = theme.useToken();
  const stage = stageKeys.find(key => key === task?.currentStageKey);
  const step = stage ? stageKeys.indexOf(stage) + 1 : task?.dagState === 'completed' ? 6 : 0;
  const handle = { width: handleSize, height: handleSize, background: isConnectable ? token.colorPrimary : token.colorBorder };
  const [status, color] = states[task?.dagState ?? 'ready'];
  const keyText = displayKey ?? (task ? formatTaskDisplayKey(task) : undefined);
  const kind = workItemKind ?? task?.workItemKind;
  const severity = defectSeverity ?? task?.defectSeverity;
  return <div style={{
    display: 'flex', flexDirection: 'column', justifyContent: 'center', gap: 9,
    width: '100%', height: '100%', padding: '10px 14px',
    background: token.colorBgContainer, color: token.colorText, fontSize: 13,
    borderRadius: task ? 12 : 28, boxShadow: token.boxShadowTertiary, boxSizing: 'border-box',
    border: '1px ' + (task?.isExternalAnchor ? 'dashed ' : 'solid ') +
      (task?.dagState === 'dependency_broken' ? token.colorError : token.colorBorder),
    borderLeft: kind === 'defect' ? '3px solid #cf1322' : undefined,
  }}>
    <Handle type="target" position={Position.Left} style={handle} isConnectable={isConnectable} />
    {task ? <>
      <div style={{ display: 'flex', alignItems: 'center', gap: 6, flexWrap: 'wrap' }}>
        {keyText && (
          <span
            data-task-display-key
            style={{
              fontFamily: "'Cascadia Code', 'Fira Code', 'JetBrains Mono', monospace",
              fontSize: 11.5,
              fontWeight: 600,
              color: token.colorTextSecondary,
            }}
          >
            {keyText}
          </span>
        )}
        <DefectBadges workItemKind={kind} defectSeverity={severity} compact />
        <Tag color={color} style={{ marginInlineEnd: 0 }}>{status}</Tag>
        <b>W{task.waveIndex}</b>
        <span style={{ marginLeft: 'auto', color: token.colorTextSecondary }}>
          {task.isExternalAnchor ? '外部前置 · ' : ''}{task.priority.toUpperCase()}
        </span>
      </div>
      <strong title={task.title} style={{ ...truncate, fontSize: 15 }}>{task.title}</strong>
      {group ? <Button className="nodrag nopan" size="small" aria-expanded={!group.collapsed}
        onClick={e => { e.stopPropagation(); toggle(); }} onDoubleClick={e => e.stopPropagation()}>
        {group.collapsed ? '▸ 展开' : '▾ 折叠'}子任务 {group.done}/{group.total}
      </Button> : <div style={{ display: 'flex', gap: 8, alignItems: 'center' }}>
        <span>{stage ? stageNames[stage] : step ? '归档' : '未进入阶段'} {step}/6</span>
        <div style={{ display: 'flex', flex: 1, gap: 3 }}>
          {stageKeys.map((key, i) => <span key={key} style={{
            height: 4, flex: 1, background: i < step ? token.colorPrimary : token.colorFillSecondary,
          }} />)}
        </div>
      </div>}
      <span title={agent} style={{ ...truncate, color: token.colorTextSecondary }}>
        {agent || '未指派'}{task.parallelGroup && ' · ' + task.parallelGroup}
      </span>
    </> : <strong style={{ textAlign: 'center' }}>{label}</strong>}
    <Handle type="source" position={Position.Right} style={handle} isConnectable={isConnectable} />
  </div>;
}
const nodeTypes = { task: DagNode };

interface Props {
  workspace: string;
  overview: ReturnType<typeof useTaskDag>;
  revision: number;
  parent?: string;
  onParent: (id?: string) => void;
  readOnly: boolean;
  names: Record<string, string>;
  tasks?: TaskDto[];
  onOpen: (id: string) => void;
  onRefresh: () => void;
  onCreate?: () => void;
}

export default function TaskDagView({ workspace, overview, parent, onParent, readOnly, names, tasks,
  onOpen, onRefresh, revision, onCreate }: Props) {
  const { message } = App.useApp();
  const { token } = theme.useToken();
  const tasksById = useMemo(() => new Map(tasks?.map(t => [t.taskId, t])), [tasks]);
  const assignees = useMemo(() => new Map(tasks?.map(t => [
    t.taskId, t.executionView?.activeExecutions.find(e => e.agentId)?.agentId ?? t.executionView?.assignedPendingAgent,
  ])), [tasks]);
  const api = useMemo(() => taskDagApi(workspace), [workspace]);
  const scope = useTaskDag(workspace, !!parent, revision, parent);
  const { graph, nodes: byId, failed } = parent ? scope : overview;
  const [filters, setFilters] = useState({ unfinished: true, critical: false, virtual: true });
  const [hover, setHover] = useState<string>();
  const [selected, select] = useState<string>();
  const [edgeId, selectEdge] = useState<string>();
  const [busy, setBusy] = useState(false);
  const flow = useRef<ReactFlowInstance<FlowNode, Edge> | null>(null);
  const [canvasSize, setCanvasSize] = useState<{ width: number; height: number }>();
  const measureCanvas = React.useCallback((canvas: HTMLDivElement | null) => {
    if (!canvas) return;
    const measure = () => {
      const { clientWidth: width, clientHeight: height } = canvas;
      setCanvasSize(prev => prev?.width === width && prev.height === height ? prev : { width, height });
    };
    measure();
    if (typeof ResizeObserver === 'undefined') return;
    const observer = new ResizeObserver(measure);
    observer.observe(canvas);
    return () => {
      observer.disconnect();
      setCanvasSize(undefined);
    };
  }, []);
  const [folded, setFolded] = useState(new Set<string>());
  function toggle(id: string) {
    clearSelection();
    setFolded(prev => {
      const next = new Set(prev);
      if (!next.delete(id)) next.add(id);
      return next;
    });
  }
  const layout = useMemo(() => graph ? taskDagLayout(graph, filters, parent ? undefined : folded)
    : { nodes: [], edges: [] }, [graph, filters, folded, parent]);
  const visibleLinks = useMemo(() => {
    const visible = new Map<string, NonNullable<Vertex['task']>>();
    for (const { task, id } of layout.nodes) {
      if (task) visible.set(id, { ...task, predecessorIds: [], successorIds: [] });
    }
    for (const { source, target } of layout.edges) {
      if (visible.has(source) && visible.has(target)) {
        visible.get(source)!.successorIds.push(target);
        visible.get(target)!.predecessorIds.push(source);
      }
    }
    return visible;
  }, [layout]);
  const focus = hover || selected;
  const chain = useMemo(() => {
    if (!focus || !visibleLinks.has(focus)) return;
    return new Set([...reachable(visibleLinks, focus, 'predecessorIds'), ...reachable(visibleLinks, focus, 'successorIds')]);
  }, [focus, visibleLinks]);
  const chosen = layout.edges.find(edge => edge.id === edgeId && edge.editable);
  const writable = !readOnly && !busy;
  const nodes: FlowNode[] = layout.nodes.map(vertex => {
    const { task, id, position } = vertex;
    const matched = tasksById.get(id);
    const assigned = assignees.get(id);
    const agentId = assigned || task?.preferredAgentId;
    const agent = agentId ? (assigned ? '' : '首选 · ') + (names[agentId] || agentId) : undefined;
    const displayKey = task ? formatTaskDisplayKey(matched, task) : undefined;
    return {
      // Fixed nodes still need nopan or the canvas captures clicks before onNodeClick.
      id, position, type: 'task', className: 'nopan',
      ...(task ? taskGeometry : virtualGeometry),
      data: {
        ...vertex,
        agent,
        displayKey,
        workItemKind: matched?.workItemKind ?? task?.workItemKind,
        defectSeverity: matched?.defectSeverity ?? task?.defectSeverity,
        toggle: () => toggle(id),
      },
      connectable: writable && !!task && !task.isExternalAnchor && !vertex.group?.collapsed,
      ariaLabel: task?.title || vertex.label,
      style: {
        opacity: chain && !chain.has(id) ? 0.32 : 1,
        outline: id === focus ? '2px solid ' + token.colorPrimary : undefined,
        borderRadius: 12,
      },
    };
  });
  const edges: Edge[] = layout.edges.map(({ id, source, target, broken, dashed, editable }) => {
    const highlight = chosen?.id === id || (chain?.has(source) && chain.has(target));
    const color = broken ? token.colorError : highlight ? token.colorPrimary : token.colorTextTertiary;
    return {
      id, source, target, type: 'smoothstep', selectable: writable && editable,
      markerEnd: { type: MarkerType.ArrowClosed, color },
      style: { stroke: color, strokeWidth: highlight ? 3 : 1.6, strokeDasharray: dashed ? '5 5' : undefined,
        opacity: chain && !highlight ? 0.2 : 1 },
    };
  });

  const viewport = canvasSize?.width && canvasSize.height && nodes.length
    ? fitViewport(nodes, canvasSize.width, canvasSize.height, selected) : undefined;
  function fitGraph() {
    if (viewport) void flow.current?.setViewport(viewport);
  }

  async function change(write: () => Promise<unknown>) {
    if (!writable) return;
    setBusy(true);
    try {
      await write();
      selectEdge(undefined);
      onRefresh();
    } catch (error) {
      message.error(dependencyError(error, byId) || '依赖未能更新，请刷新后重试。');
    } finally { setBusy(false); }
  }

  function connect({ source, target }: Connection) {
    if (![source, target].every(id => nodes.some(n => n.id === id && n.connectable))) return;
    // The controlled graph only renders committed edges, including after a race with another writer.
    void change(async () => {
      const validation = await api.validate(target, [source]);
      if (!validation.valid) throw validation.invalidItems[0];
      await api.add({ predecessorTaskId: source, successorTaskId: target });
    });
  }

  function clearSelection() {
    selectEdge(undefined);
    select(undefined);
    setHover(undefined);
  }

  const parents = [...overview.nodes.values()].filter(n => n.isContainer);
  return <section aria-label="任务依赖流程图" style={{
    display: 'flex', flexDirection: 'column', minHeight: 0, flex: 1, gap: 8, overflow: 'auto',
  }}>
    <Space wrap size={[14, 8]}>
      <span>按任务聚焦</span>
      <Select aria-label="按任务聚焦" showSearch optionFilterProp="label" style={{ width: 210 }}
        value={parent ?? ''} onChange={id => { clearSelection(); onParent(id || undefined); }}
        options={[{ value: '', label: '工作区全景' },
          ...parents.map(n => {
            const matched = tasksById.get(n.taskId);
            return { value: n.taskId, label: taskTitleWithNumber(n, matched) };
          })]} />
      {([['unfinished', '仅看未完成'], ['critical', '仅看关键路径'], ['virtual', '显示 Fork-Join 虚拟节点']] as const)
        .map(([key, label]) => <Checkbox key={key} checked={filters[key]} onChange={event => {
          clearSelection();
          setFilters({ ...filters, [key]: event.target.checked });
        }}>{label}</Checkbox>)}
      <Button size="small" onClick={fitGraph}>自适应缩放</Button>
      <Button size="small" onClick={onRefresh}>刷新流程图</Button>
      {chosen && !readOnly && <Button size="small" danger loading={busy}
        onClick={() => change(() => api.remove(chosen.id))}>断开依赖</Button>}
    </Space>
    <Space wrap style={{ fontSize: 13, color: token.colorTextSecondary }}>
      <b>箭头方向：先决任务 → 后续任务（被依赖者先执行）</b>
      {readOnly ? '只读模式，无法修改依赖' : '从右侧圆点拖到后续任务左侧可添加依赖，选中连线可断开。'}
    </Space>
    {failed ? <Alert type="warning" message="流程图加载失败，请检查网络后重试。"
      action={<Button onClick={onRefresh}>重试</Button>} /> : !graph ? <Spin /> : !nodes.length ?
      <Empty description="当前范围没有匹配的任务">
        <Button onClick={() => {
          onParent(undefined);
          setFilters({ unfinished: false, critical: false, virtual: true });
          onRefresh();
        }}>查看全部任务</Button>
        {onCreate && <Button type="primary" onClick={onCreate}>新建任务</Button>}
      </Empty> :
      <div ref={measureCanvas} style={{ minHeight: 300, flex: 1, background: token.colorFillQuaternary, borderRadius: 12 }}>
        {canvasSize && <ReactFlow<FlowNode, Edge>
          key={JSON.stringify([workspace, parent, filters])} nodes={nodes} edges={edges} nodeTypes={nodeTypes}
          onInit={instance => { flow.current = instance; }} defaultViewport={viewport} onlyRenderVisibleElements
          minZoom={0.05} maxZoom={maxZoom} nodesDraggable={false} nodesConnectable={writable} deleteKeyCode={null}
          onNodeMouseEnter={(_, node) => setHover(node.data.task?.taskId)}
          onNodeMouseLeave={() => setHover(undefined)}
          zoomOnDoubleClick={false}
          onNodeDoubleClick={(_, node) => { if (node.data.group?.collapsed) toggle(node.id); }}
          onNodeClick={(_, node) => {
            if (!node.data.task) return;
            select(node.id);
            selectEdge(undefined);
            if (!node.data.group?.collapsed) onOpen(node.id);
          }}
          onPaneClick={clearSelection}
          onConnect={writable ? connect : undefined}
          onEdgeClick={writable ? (_, edge) => { clearSelection(); selectEdge(edge.id); } : undefined}
        >
          <Controls showInteractive={false} showFitView={false}>
            <ControlButton onClick={fitGraph} title="自适应缩放" aria-label="自适应缩放">
              <FullscreenOutlined />
            </ControlButton>
          </Controls>
          <Background color={token.colorBorder} gap={18} />
        </ReactFlow>}
      </div>}
  </section>;
}
