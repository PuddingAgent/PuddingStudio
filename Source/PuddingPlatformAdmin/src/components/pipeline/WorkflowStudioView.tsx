import { useViewportMode } from '@/hooks/useViewportMode';
import { errorContent } from '@/components/RecoveryMessage';
import {
  ApartmentOutlined,
  ApiOutlined,
  BranchesOutlined,
  ClockCircleOutlined,
  CodeOutlined,
  DeleteOutlined,
  FieldNumberOutlined,
  FilterOutlined,
  GlobalOutlined,
  LayoutOutlined,
  MenuFoldOutlined,
  MenuUnfoldOutlined,
  PlusOutlined,
  RobotOutlined,
  SafetyCertificateOutlined,
  SaveOutlined,
  StarOutlined,
  SwapOutlined,
  TagsOutlined,
  ThunderboltOutlined,
  ToolOutlined,
  UserOutlined,
} from '@ant-design/icons';
import {
  Background,
  Controls,
  Handle,
  useEdges,
  useUpdateNodeInternals,
  MarkerType,
  Position,
  ReactFlow,
  applyEdgeChanges,
  applyNodeChanges,
  type Connection,
  type Edge,
  type EdgeChange,
  type Node,
  type NodeChange,
  type NodeProps,
} from '@xyflow/react';
// 保留 d3 对 selection 的扩展，打包时丢失 interrupt 会导致缩放按钮与自动居中失效。
import 'd3-transition';
import '@xyflow/react/dist/style.css';
import {
  App,
  Button,
  Empty,
  Input,
  InputNumber,
  Popconfirm,
  Segmented,
  Select,
  Space,
  Spin,
  Switch,
  Tabs,
  Tag,
  Typography,
} from 'antd';
import React, { useCallback, useEffect, useMemo, useState } from 'react';
import type { PipelineCatalogComponent, PipelineCatalogPort } from '@/services/platform/pipelineTypes';
import { getPipelineCatalog, resolvePipelinePorts } from '@/services/platform/pipelineApi';
import type { WorkspaceAgentDto } from '@/services/platform/api';
import {
  INHERIT_WORKSPACE_DEFAULT_ROUTE,
  usePipelineLlmRouteOptions,
} from './usePipelineLlmRouteOptions';
import {
  convertPipelineDsl,
  deletePipelineDefinition,
  listCustomEvents,
  listPipelineDefinitions,
  savePipelineDsl,
  seedIssueToCommitTemplate,
  seedMainAgentDirectTemplate,
} from '@/services/platform/pipelineApi';
import {
  EDGE_OUTCOME_META,
  GATE_MODE_LABELS,
  ISOLATION_LABELS,
  NODE_KIND_LABELS,
  normalizeGateMode,
  normalizeIsolationMode,
  type PipelineApprovalGateMode,
  type PipelineEdgeOutcome,
  type PipelineEdgeSpec,
  type PipelineGraphDocument,
  type PipelineNodeHookSpec,
  type PipelineNodeKind,
  type PipelineNodeSpec,
  type TaskPipelineCustomEventRecord,
  type TaskPipelineDefinitionRecord,
  type WorkspaceIsolationMode,
} from '@/services/platform/pipelineTypes';

import { createPortEdge, effectivePort, isReturnEdge } from './workflowPorts';

const { Text } = Typography;
const { TextArea } = Input;

type StudioEditorMode = 'canvas' | 'yaml' | 'json';

const COMPONENT_PALETTE: Array<{
  group: 'agents' | 'jev' | 'code' | 'flow';
  kind: PipelineNodeKind;
  title: string;
  desc: string;
  componentType: string;
  color: string;
  icon: React.ReactNode;
  defaultConfig?: Record<string, string>;
}> = [
  // ── 1. 智能体与人工 ──
  {
    group: 'agents',
    kind: 'subAgent',
    title: '子智能体处理组件',
    desc: '创建独立运行的子智能体（默认执行者）',
    componentType: 'agent.subagent',
    color: '#2563eb',
    icon: <ApartmentOutlined />,
  },
  {
    group: 'agents',
    kind: 'mainAgent',
    title: '主智能体路由组件',
    desc: '显式路由给工作区主智能体决策或接管',
    componentType: 'agent.main',
    color: '#7c3aed',
    icon: <RobotOutlined />,
  },
  {
    group: 'agents',
    kind: 'humanGate',
    title: '人工审批关卡',
    desc: '显式暂停等待人工审批或改写交接包',
    componentType: 'human.gate',
    color: '#d97706',
    icon: <UserOutlined />,
  },
  // ── 2. 判定与评估（Jev 决策模型驱动） ──
  {
    group: 'jev',
    kind: 'classifier',
    title: 'Jev 分类器',
    desc: '调用 IJevDecisionService (Choice) 离散分类路由',
    componentType: 'jev.classifier',
    color: '#0284c7',
    icon: <TagsOutlined />,
    defaultConfig: {
      instructions: '请将输入归类到最匹配的类别',
      choicesJson: '{"bug":"缺陷修复","feature":"新功能","question":"咨询问题"}',
    },
  },
  {
    group: 'jev',
    kind: 'scorer',
    title: 'Jev 打分器',
    desc: '调用 IJevDecisionService (Score) 量化评分并按阈值放行',
    componentType: 'jev.scorer',
    color: '#ea580c',
    icon: <StarOutlined />,
    defaultConfig: {
      instructions: '请从完整性、正确性与安全性对本轮交付打分',
      scoreCriteriaJson: '["1 - 不可接受","2 - 较差","3 - 合格","4 - 良好","5 - 优秀"]',
      threshold: '3.0',
    },
  },
  {
    group: 'jev',
    kind: 'judge',
    title: 'Jev 判断器',
    desc: '调用 IJevDecisionService (Noul) 校准概率真/假裁决',
    componentType: 'jev.judge',
    color: '#059669',
    icon: <SafetyCertificateOutlined />,
    defaultConfig: {
      instructions: '判断当前交付是否已充分满足全部验收标准',
      trueCriteria: '已完整实现并给出明确验证证据',
      falseCriteria: '存在遗漏、错误或仍在向用户反问',
      trueThreshold: '0.6',
    },
  },
  {
    group: 'jev',
    kind: 'checker',
    title: '独立检查器',
    desc: '由只读子智能体检查任务是否符合完成条件',
    componentType: 'checker.classifier',
    color: '#0891b2',
    icon: <SafetyCertificateOutlined />,
  },
  // ── 3. 代码与外部集成 ──
  {
    group: 'code',
    kind: 'codeExec',
    title: 'Python / C# 代码执行',
    desc: '在隔离目录运行 Python 脚本或编译执行 C# 代码',
    componentType: 'runtime.code_exec',
    color: '#4f46e5',
    icon: <CodeOutlined />,
    defaultConfig: {
      language: 'python',
      code: 'import os\nprint("Run:", os.environ.get("PUDDING_RUN_ID"))',
      timeoutSeconds: '60',
    },
  },
  {
    group: 'code',
    kind: 'httpRequest',
    title: 'WEB 请求 (HTTP)',
    desc: '向外部 API / Webhook 发送 HTTP 请求并解析响应',
    componentType: 'net.http_request',
    color: '#0d9488',
    icon: <GlobalOutlined />,
    defaultConfig: {
      method: 'POST',
      url: 'https://httpbin.org/post',
      headersJson: '{"Content-Type":"application/json"}',
      bodyTemplate: '{"runId":"{{runId}}","summary":"{{upstream}}"}',
      timeoutSeconds: '30',
    },
  },
  {
    group: 'code',
    kind: 'tool',
    title: '确定性工具组件',
    desc: '执行内置采集 / Git Commit 等确定性动作',
    componentType: 'builtin.git.commit',
    color: '#0f766e',
    icon: <ToolOutlined />,
  },
  // ── 4. 流程控制与事件 ──
  {
    group: 'flow',
    kind: 'counter',
    title: '计数器组件',
    desc: '统计循环/重试次数，超限自动走打回或熔断分支',
    componentType: 'flow.counter',
    color: '#9333ea',
    icon: <FieldNumberOutlined />,
    defaultConfig: {
      counterKey: 'loop_count',
      maxCount: '3',
      increment: '1',
    },
  },
  {
    group: 'flow',
    kind: 'condition',
    title: '条件分支 / 触发器',
    desc: '按文本包含/正则/计数器阈值决定走向完成或打回分支',
    componentType: 'flow.condition',
    color: '#ca8a04',
    icon: <FilterOutlined />,
    defaultConfig: {
      field: 'upstream',
      operator: 'contains',
      value: 'PASS',
    },
  },
  {
    group: 'flow',
    kind: 'delay',
    title: '延迟等待组件',
    desc: '挂起指定秒数后自动恢复推进（冷却 / 轮询等待）',
    componentType: 'flow.delay',
    color: '#64748b',
    icon: <ClockCircleOutlined />,
    defaultConfig: {
      delaySeconds: '10',
    },
  },
  {
    group: 'flow',
    kind: 'transform',
    title: '数据模板变换',
    desc: '重组上游交接摘要与输入载荷为标准下游上下文',
    componentType: 'flow.transform',
    color: '#2563eb',
    icon: <SwapOutlined />,
    defaultConfig: {
      template: '## 下游处理上下文\n{{upstream}}',
    },
  },
  {
    group: 'flow',
    kind: 'eventEmit',
    title: '自定义事件发射',
    desc: '向事件总线广播自定义事件触发下游其他 Workflow',
    componentType: 'event.emit',
    color: '#db2777',
    icon: <ThunderboltOutlined />,
  },
];

const COMPONENT_GROUPS: Array<{ key: 'agents' | 'jev' | 'code' | 'flow'; label: string }> = [
  { key: 'agents', label: '智能体与人工' },
  { key: 'jev', label: '判定与评估（Jev）' },
  { key: 'code', label: '代码与外部集成' },
  { key: 'flow', label: '流程控制与事件' },
];

const CatalogContext = React.createContext<{
  components: PipelineCatalogComponent[];
  ports: Record<string, PipelineCatalogPort[]>;
}>({ components: [], ports: {} });
const portColors: Record<string, string> = { success: '#16a34a', warning: '#ca8a04', danger: '#dc2626', branch: '#2563eb', neutral: '#64748b' };

type StudioNodeData = {
  spec: PipelineNodeSpec;
  selected?: boolean;
};

const WorkflowStudioNode: React.FC<NodeProps<Node<StudioNodeData>>> = ({
  data,
  selected,
  isConnectable,
}) => {
  const { spec } = data;
  const paletteItem = COMPONENT_PALETTE.find((p) => p.kind === spec.kind);
  const accent = paletteItem?.color ?? '#2563eb';
  const gateKey = normalizeGateMode(spec.approvalGateMode);
  const isoKey = normalizeIsolationMode(spec.isolation?.mode);
  const hookCount = spec.hooks?.length ?? 0;
  const edges = useEdges();
  const usedOutcomes = edges
    .filter((e) => e.source === spec.nodeId)
    .map((e) => e.sourceHandle ?? 'completed');
  const { components, ports } = React.useContext(CatalogContext);
  const component = components.find(c => c.kind === spec.kind);
  const legal = ports[spec.nodeId] ?? [];
  const historical = [...new Set(usedOutcomes)].filter(id => !legal.some(p => p.id === id));
  const handles = [...legal, ...historical.map(id => ({ id, label: id, tone: 'neutral' }))];
  const outcomeHandles = handles.map((h, i) => ({ ...h, color: portColors[h.tone], topPct: ((i + 1) * 100) / (handles.length + 1) }));
  const updateHandles = useUpdateNodeInternals();
  const signature = JSON.stringify([component?.inputPorts, handles.map(h => h.id)]);
  useEffect(() => { updateHandles(spec.nodeId); }, [signature, spec.nodeId, updateHandles]);

  return (
    <div
      data-testid={`studio-node-${spec.nodeId}`}
      style={{
        width: 242,
        borderRadius: 12,
        background: 'var(--pudding-chat-surface)',
        border: selected
          ? `2px solid ${accent}`
          : '1px solid var(--pudding-chat-border-strong)',
        boxShadow: selected
          ? `0 0 0 3px color-mix(in srgb, ${accent} 18%, transparent)`
          : 'var(--pudding-chat-shadow-sm)',
        padding: '10px 38px 10px 14px',
        position: 'relative',
      }}
    >
      {/* 左侧输入端口 */}
      {(component?.inputPorts ?? ['in']).map((port, i, inputs) => (
        <Handle isConnectable={isConnectable} key={port} id={port} type="target" position={Position.Left} title={port}
          style={{ top: ((i + 1) * 100) / (inputs.length + 1) + '%', width: 10, height: 10, background: accent }} />
      ))}

      <div
        style={{
          display: 'flex',
          alignItems: 'center',
          justifyContent: 'space-between',
          gap: 4,
          marginBottom: 4,
        }}
      >
        <Tag
          color={accent}
          style={{ marginInlineEnd: 0, fontSize: 10.5, borderRadius: 6 }}
        >
          {NODE_KIND_LABELS[spec.kind] ?? '其他步骤'}
        </Tag>
        <Text type="secondary" style={{ fontSize: 10.5 }}>
          {spec.nodeId}
        </Text>
      </div>

      <div
        style={{
          fontSize: 13.5,
          fontWeight: 600,
          color: 'var(--pudding-chat-text)',
          marginBottom: 4,
          lineHeight: 1.35,
        }}
      >
        {spec.title}
      </div>

      {spec.objective && (
        <div
          style={{
            fontSize: 11,
            color: 'var(--pudding-chat-text-muted)',
            marginBottom: 6,
            display: '-webkit-box',
            WebkitLineClamp: 2,
            WebkitBoxOrient: 'vertical',
            overflow: 'hidden',
          }}
        >
          {spec.objective}
        </div>
      )}

      <div style={{ display: 'flex', flexWrap: 'wrap', gap: 4 }}>
        <Tag style={{ marginInlineEnd: 0, fontSize: 10 }}>
          {GATE_MODE_LABELS[gateKey] ?? '自动'}
        </Tag>
        {isoKey && (
          <Tag style={{ marginInlineEnd: 0, fontSize: 10 }}>
            <BranchesOutlined /> {ISOLATION_LABELS[isoKey] ?? isoKey}
          </Tag>
        )}
        {hookCount > 0 && (
          <Tag color="magenta" style={{ marginInlineEnd: 0, fontSize: 10 }}>
            <ApiOutlined /> {hookCount} Hook
          </Tag>
        )}
      </div>

      {/* 右侧四色多终态语义出口端口 */}
      {outcomeHandles.map((h) => (
        <React.Fragment key={h.id}>
          <span
            style={{
              position: 'absolute',
              right: 12,
              top: `${h.topPct}%`,
              transform: 'translateY(-50%)',
              fontSize: 9.5,
              fontWeight: 600,
              color: h.color,
              pointerEvents: 'none',
              userSelect: 'none',
            }}
          >
            {h.label}
          </span>
          <Handle
            isConnectable={isConnectable}
            type="source"
            id={h.id}
            position={Position.Right}
            style={{
              top: `${h.topPct}%`,
              width: 10,
              height: 10,
              background: h.color,
              border: '2px solid var(--pudding-chat-surface)',
            }}
          />
        </React.Fragment>
      ))}
    </div>
  );
};

const NODE_TYPES = {
  workflowComponent: WorkflowStudioNode,
};

function layoutDocumentNodes(doc: PipelineGraphDocument): Node<StudioNodeData>[] {
  // 按前向边分层自动排版；fallback 节点放下一行
  const forwardIncoming = new Map<string, number>();
  const children = new Map<string, string[]>();
  for (const n of doc.nodes) {
    forwardIncoming.set(n.nodeId, 0);
    children.set(n.nodeId, []);
  }
  for (const e of doc.edges) {
    if (!isReturnEdge(e)) {
      children.get(e.fromNodeId)?.push(e.toNodeId);
      forwardIncoming.set(e.toNodeId, (forwardIncoming.get(e.toNodeId) ?? 0) + 1);
    }
  }

  const level = new Map<string, number>();
  const queue: string[] = [];
  for (const n of doc.nodes) {
    if ((forwardIncoming.get(n.nodeId) ?? 0) === 0) {
      level.set(n.nodeId, 0);
      queue.push(n.nodeId);
    }
  }
  while (queue.length > 0) {
    const cur = queue.shift()!;
    const curLvl = level.get(cur) ?? 0;
    for (const next of children.get(cur) ?? []) {
      const nextLvl = Math.max(level.get(next) ?? 0, curLvl + 1);
      level.set(next, nextLvl);
      const remaining = (forwardIncoming.get(next) ?? 1) - 1;
      forwardIncoming.set(next, remaining);
      if (remaining === 0) queue.push(next);
    }
  }

  const rowByCol = new Map<number, number>();
  let fallbackCol = 1;
  return doc.nodes.map((spec, idx) => {
    let x = spec.positionX;
    let y = spec.positionY;
    if (typeof x !== 'number' || typeof y !== 'number') {
      if (level.has(spec.nodeId)) {
        const col = level.get(spec.nodeId) ?? idx;
        const row = rowByCol.get(col) ?? 0;
        rowByCol.set(col, row + 1);
        x = 40 + col * 310;
        y = 50 + row * 190;
      } else {
        x = 40 + fallbackCol * 310;
        y = 280;
        fallbackCol++;
      }
    }
    return {
      id: spec.nodeId,
      type: 'workflowComponent',
      position: { x, y },
      data: { spec },
    };
  });
}

function documentEdgesToFlow(doc: PipelineGraphDocument): Edge[] {
  return doc.edges.map((e) => {
    const outcome = effectivePort(e);
    const meta = EDGE_OUTCOME_META[outcome] ?? { label: outcome, color: portColors.branch, dashed: isReturnEdge(e) };
    return {
      id: e.edgeId,
      source: e.fromNodeId,
      sourceHandle: outcome,
      targetHandle: e.targetPort || 'in',
      target: e.toNodeId,
      label: `${meta.label}${e.maxRetries && isReturnEdge(e) ? ` (≤${e.maxRetries})` : ''}`,
      animated: outcome === 'completed',
      style: {
        stroke: meta.color,
        strokeWidth: 2,
        strokeDasharray: meta.dashed ? '6 4' : undefined,
      },
      labelStyle: {
        fill: meta.color,
        fontSize: 11,
        fontWeight: 600,
      },
      markerEnd: {
        type: MarkerType.ArrowClosed,
        color: meta.color,
      },
      data: { spec: e },
    };
  });
}

function createBlankDocument(workspaceId: string): PipelineGraphDocument {
  const suffix = Math.random().toString(36).slice(2, 6);
  return {
    schemaVersion: 'pudding.agent-orchestration/v3.1',
    graphId: `workflow-${suffix}`,
    workspaceId,
    title: '新建自定义 Workflow',
    objective: '由多阶段独立子智能体协作完成任务',
    maxConcurrency: 2,
    defaultIsolation: {
      mode: 'shareSerialWorktree',
      fallbackMode: 'directoryWeakIsolation',
    },
    nodes: [
      {
        nodeId: 'step-1',
        kind: 'subAgent',
        title: '需求分析与实现',
        objective: '分析任务需求并在隔离工作区完成交付',
        componentType: 'agent.subagent',
        permissionMode: 'explicitWrite',
        approvalGateMode: 'auto',
        completionGate: {
          maxVerificationLoops: 3,
          requireL1Pass: false,
          l2Checker: { enabled: true },
        },
        handoffContract: {
          requireSummary: true,
          includeGitSnapshot: true,
          downstreamContextMode: 'append',
        },
        hooks: [],
      },
    ],
    edges: [],
  };
}

export interface WorkflowStudioViewProps {
  workspaceId: string;
  agents: WorkspaceAgentDto[];
  initialGraphId?: string | null;
}

export const WorkflowStudioView: React.FC<WorkflowStudioViewProps> = ({
  workspaceId,
  agents,
  initialGraphId,
}) => {
  const { message } = App.useApp();
  const mobile = useViewportMode() === 'mobile';
  const fieldId = React.useId();
  const [previewId, setPreviewId] = useState<string>();

  const [definitions, setDefinitions] = useState<TaskPipelineDefinitionRecord[]>([]);
  const [customEvents, setCustomEvents] = useState<TaskPipelineCustomEventRecord[]>([]);
  const [loading, setLoading] = useState(true);
  const [saving, setSaving] = useState(false);
  const { selectOptions: llmRouteOptions, loading: loadingLlmRoutes } =
    usePipelineLlmRouteOptions(!mobile);

  const [doc, setDoc] = useState<PipelineGraphDocument>(() =>
    createBlankDocument(workspaceId),
  );
  const [components, setComponents] = useState<PipelineCatalogComponent[]>([]);
  const [resolved, setResolved] = useState<{ key: string; ports: Record<string, PipelineCatalogPort[]> }>({ key: '', ports: {} });
  // 预览已保存的模板，不用切换模板的操作覆盖宽屏画布或代码编辑器里未保存的内容。
  const preview = mobile
    ? definitions.find(d => d.graphId === (previewId ?? doc.graphId)) ?? definitions[0]
    : undefined;
  const visibleDoc = preview?.document ?? doc;
  const portQuery = JSON.stringify(visibleDoc.nodes.map(n => ({
    nodeId: n.nodeId, kind: n.kind, config: n.config,
    legacyRejected: visibleDoc.edges.some(e => e.fromNodeId === n.nodeId && !e.sourcePort && e.outcome === 'rejected'),
  })));
  useEffect(() => {
    let active = true;
    getPipelineCatalog(workspaceId).then(items => { if (active) setComponents(items); })
      .catch(() => { if (active) message.error('组件目录加载失败'); });
    return () => { active = false; };
  }, [workspaceId, message]);
  useEffect(() => {
    let active = true;
    const timer = setTimeout(() => {
      resolvePipelinePorts(workspaceId, JSON.parse(portQuery)).then(ports => {
        if (active) setResolved({ key: workspaceId + portQuery, ports });
      }).catch(() => { if (active) message.error('节点端口加载失败'); });
    }, 100);
    return () => { active = false; clearTimeout(timer); };
  }, [portQuery, workspaceId, message]);
  const ports = resolved.key === workspaceId + portQuery ? resolved.ports : {};
  const [currentRevision, setCurrentRevision] = useState<number>(0);
  const [flowNodes, setFlowNodes] = useState<Node<StudioNodeData>[]>([]);
  const [flowEdges, setFlowEdges] = useState<Edge[]>([]);

  const [editorMode, setEditorMode] = useState<StudioEditorMode>('canvas');
  const [codeText, setCodeText] = useState('');
  const [codeError, setCodeError] = useState<string | null>(null);

  const [selectedNodeId, setSelectedNodeId] = useState<string | null>(null);
  const [selectedEdgeId, setSelectedEdgeId] = useState<string | null>(null);
  const [leftOpen, setLeftOpen] = useState(true);
  const [rightOpen, setRightOpen] = useState(true);
  const [paletteQuery, setPaletteQuery] = useState('');

  const loadDocumentIntoCanvas = useCallback(
    (nextDoc: PipelineGraphDocument, rev = 0, yamlHint?: string | null) => {
      setDoc(nextDoc);
      setCurrentRevision(rev);
      setFlowNodes(layoutDocumentNodes(nextDoc));
      setFlowEdges(documentEdgesToFlow(nextDoc));
      setSelectedNodeId(nextDoc.nodes[0]?.nodeId ?? null);
      setSelectedEdgeId(null);
      setCodeError(null);
      if (yamlHint) {
        setCodeText(yamlHint);
      } else {
        setCodeText(JSON.stringify(nextDoc, null, 2));
      }
    },
    [],
  );

  const loadAll = useCallback(async () => {
    setLoading(true);
    try {
      const [defs, evts] = await Promise.all([
        listPipelineDefinitions(workspaceId),
        listCustomEvents(workspaceId).catch(() => []),
      ]);
      setPreviewId(undefined);
      setDefinitions(defs);
      setCustomEvents(evts);
      if (defs.length > 0) {
        const target =
          (initialGraphId && defs.find((d) => d.graphId === initialGraphId)) ||
          defs[0];
        loadDocumentIntoCanvas(
          target.document,
          target.currentRevision,
          target.definitionYaml,
        );
      } else {
        loadDocumentIntoCanvas(createBlankDocument(workspaceId), 0);
      }
    } catch (err) {
      message.error(errorContent(err, '加载工作流模板失败'));
    } finally {
      setLoading(false);
    }
  }, [workspaceId, initialGraphId, loadDocumentIntoCanvas, message]);

  useEffect(() => {
    void loadAll();
  }, [loadAll]);

  // 同步文档改动到 React Flow 状态（保留当前节点拖拽坐标）
  const updateDocument = useCallback(
    (updater: (prev: PipelineGraphDocument) => PipelineGraphDocument) => {
      setDoc((prev) => {
        const next = updater(prev);
        setFlowNodes((curNodes) => {
          const posMap = new Map(curNodes.map((n) => [n.id, n.position]));
          const laid = layoutDocumentNodes(next);
          return laid.map((n) => ({
            ...n,
            position: posMap.get(n.id) ?? n.position,
          }));
        });
        setFlowEdges(documentEdgesToFlow(next));
        return next;
      });
    },
    [],
  );

  const buildDocumentWithPositions = useCallback((): PipelineGraphDocument => {
    const posMap = new Map(flowNodes.map((n) => [n.id, n.position]));
    return {
      ...doc,
      nodes: doc.nodes.map((n) => {
        const p = posMap.get(n.nodeId);
        return p ? { ...n, positionX: Math.round(p.x), positionY: Math.round(p.y) } : n;
      }),
    };
  }, [doc, flowNodes]);

  const handleModeSwitch = async (nextMode: StudioEditorMode) => {
    if (nextMode === editorMode) return;
    setCodeError(null);
    if (nextMode === 'json') {
      const snap = buildDocumentWithPositions();
      setCodeText(JSON.stringify(snap, null, 2));
      setEditorMode('json');
      return;
    }
    if (nextMode === 'yaml') {
      const snap = buildDocumentWithPositions();
      try {
        const converted = await convertPipelineDsl(workspaceId, {
          source: JSON.stringify(snap),
          sourceLanguage: 'json',
          targetLanguage: 'yaml',
        });
        setCodeText(converted.yaml);
      } catch {
        setCodeText(JSON.stringify(snap, null, 2));
      }
      setEditorMode('yaml');
      return;
    }
    // 从代码切回画布时尝试解析同步
    try {
      const converted = await convertPipelineDsl(workspaceId, {
        source: codeText,
        sourceLanguage: editorMode === 'yaml' ? 'yaml' : 'json',
        targetLanguage: 'json',
      });
      loadDocumentIntoCanvas(converted.document, currentRevision, converted.yaml);
      setEditorMode('canvas');
    } catch (err) {
      setCodeError(err instanceof Error ? err.message : '契约校验失败，请修正后再切回画布');
    }
  };

  const handleSave = async () => {
    setSaving(true);
    setCodeError(null);
    try {
      const source =
        editorMode === 'canvas'
          ? JSON.stringify(buildDocumentWithPositions(), null, 2)
          : codeText;
      const lang = editorMode === 'canvas' ? 'json' : editorMode;
      const saved = await savePipelineDsl(workspaceId, {
        source,
        language: lang,
      });
      setDefinitions((prev) => [
        saved,
        ...prev.filter((d) => d.graphId !== saved.graphId),
      ]);
      loadDocumentIntoCanvas(
        saved.document,
        saved.currentRevision,
        saved.definitionYaml,
      );
      message.success(`已保存 Workflow「${saved.title}」v${saved.currentRevision}`);
    } catch (err) {
      const details = (err as { response?: { data?: { message?: string } }; info?: { errorMessage?: string } })?.response?.data?.message;
      const msg = details || (err instanceof Error ? err.message : '保存失败');
      setCodeError(msg);
      message.error(msg);
    } finally {
      setSaving(false);
    }
  };

  const handleSeedBuiltin = async (kind: 'issue' | 'main') => {
    setSaving(true);
    try {
      const saved =
        kind === 'issue'
          ? await seedIssueToCommitTemplate(workspaceId)
          : await seedMainAgentDirectTemplate(workspaceId);
      setDefinitions((prev) => [
        saved,
        ...prev.filter((d) => d.graphId !== saved.graphId),
      ]);
      loadDocumentIntoCanvas(
        saved.document,
        saved.currentRevision,
        saved.definitionYaml,
      );
      message.success(`已导入模板「${saved.title}」`);
    } catch (err) {
      message.error(errorContent(err, '导入模板失败'));
    } finally {
      setSaving(false);
    }
  };

  const handleDeleteDef = async (graphId: string) => {
    try {
      await deletePipelineDefinition(workspaceId, graphId);
      const remaining = definitions.filter((d) => d.graphId !== graphId);
      setDefinitions(remaining);
      if (doc.graphId === graphId) {
        if (remaining.length > 0) {
          loadDocumentIntoCanvas(
            remaining[0].document,
            remaining[0].currentRevision,
            remaining[0].definitionYaml,
          );
        } else {
          loadDocumentIntoCanvas(createBlankDocument(workspaceId), 0);
        }
      }
      message.success('已删除工作流模板');
    } catch (err) {
      message.error(errorContent(err, '删除失败'));
    }
  };

  const handleAddComponent = (item: (typeof COMPONENT_PALETTE)[number]) => {
    const idx = doc.nodes.length + 1;
    let id = `${item.kind}-${idx}`;
    while (doc.nodes.some((n) => n.nodeId === id)) {
      id = `${item.kind}-${idx}-${Math.random().toString(36).slice(2, 5)}`;
    }
    const newNode: PipelineNodeSpec = {
      nodeId: id,
      kind: item.kind,
      title: `${item.title} ${idx}`,
      objective: item.desc,
      componentType: item.componentType,
      permissionMode:
        item.kind === 'subAgent' || item.kind === 'mainAgent' || item.kind === 'tool'
          ? 'explicitWrite'
          : 'readOnly',
      approvalGateMode: item.kind === 'humanGate' ? 'approveBeforeHandoff' : 'auto',
      emitEventType: item.kind === 'eventEmit' ? 'custom.workflow.milestone' : undefined,
      completionGate: {
        maxVerificationLoops: item.kind === 'subAgent' ? 3 : 1,
        requireL1Pass: false,
        l2Checker: { enabled: item.kind === 'subAgent' || item.kind === 'checker' },
      },
      handoffContract: {
        requireSummary: true,
        includeGitSnapshot: true,
        downstreamContextMode: 'append',
      },
      hooks: [],
      config: item.defaultConfig ? { ...item.defaultConfig } : {},
      positionX: 60 + (doc.nodes.length % 4) * 300,
      positionY: 60 + Math.floor(doc.nodes.length / 4) * 200,
    };

    updateDocument((prev) => ({
      ...prev,
      nodes: [...prev.nodes, newNode],
    }));
    setSelectedNodeId(newNode.nodeId);
    setSelectedEdgeId(null);
  };

  const onNodesChange = useCallback((changes: NodeChange<Node<StudioNodeData>>[]) => {
    setFlowNodes((nds) => applyNodeChanges(changes, nds));
  }, []);

  const onEdgesChange = useCallback((changes: EdgeChange<Edge>[]) => {
    setFlowEdges((eds) => applyEdgeChanges(changes, eds));
  }, []);

  const onConnect = useCallback(
    (conn: Connection) => {
      const newEdge = createPortEdge(conn, ports[conn.source] ?? []);
      if (!newEdge) return;
      const edgeId = newEdge.edgeId;
      updateDocument((prev) => ({
        ...prev,
        edges: [...prev.edges, newEdge],
      }));
      setSelectedEdgeId(edgeId);
      setSelectedNodeId(null);
    },
    [ports, updateDocument],
  );

  const selectedNode = useMemo(
    () => doc.nodes.find((n) => n.nodeId === selectedNodeId) ?? null,
    [doc.nodes, selectedNodeId],
  );

  const selectedEdge = useMemo(
    () => doc.edges.find((e) => e.edgeId === selectedEdgeId) ?? null,
    [doc.edges, selectedEdgeId],
  );

  const updateSelectedNode = (patch: Partial<PipelineNodeSpec>) => {
    if (!selectedNodeId) return;
    updateDocument((prev) => ({
      ...prev,
      nodes: prev.nodes.map((n) =>
        n.nodeId === selectedNodeId ? { ...n, ...patch } : n,
      ),
    }));
  };

  const updateSelectedEdge = (patch: Partial<PipelineEdgeSpec>) => {
    if (!selectedEdgeId) return;
    updateDocument((prev) => ({
      ...prev,
      edges: prev.edges.map((e) =>
        e.edgeId === selectedEdgeId ? { ...e, ...patch } : e,
      ),
    }));
  };

  const updateSelectedNodeConfig = (key: string, value: string) => {
    if (!selectedNode) return;
    const config = { ...selectedNode.config };
    if (key === 'threshold') delete config.passThreshold;
    if (value.trim()) config[key] = value;
    else delete config[key];
    updateSelectedNode({ config });
  };

  if (loading) {
    return (
      <div style={{ height: '100%', display: 'flex', alignItems: 'center', justifyContent: 'center' }}>
        <Spin />
      </div>
    );
  }

  if (mobile) {
    return (
      <div data-testid="workflow-studio-view"
        style={{ display: 'flex', flexDirection: 'column', minHeight: 0, height: '100%', gap: 6 }}>
        <Text type="secondary">只读预览 · 拖动平移，双指缩放。请在宽屏上编辑连线。</Text>
        {preview ? (
          <>
            <Select
              aria-label="查看工作流"
              value={preview.graphId}
              options={definitions.map(d => ({ value: d.graphId, label: d.title }))}
              onChange={setPreviewId}
            />
            <div style={{ flex: 1, minHeight: 0 }}>
              <CatalogContext.Provider value={{ components, ports }}>
                <ReactFlow
                  key={preview.graphId}
                  defaultNodes={layoutDocumentNodes(visibleDoc)}
                  defaultEdges={documentEdgesToFlow(visibleDoc)}
                  nodeTypes={NODE_TYPES}
                  nodesDraggable={false}
                  nodesConnectable={false}
                  edgesReconnectable={false}
                  elementsSelectable={false}
                  nodesFocusable={false}
                  edgesFocusable={false}
                  deleteKeyCode={null}
                  panOnDrag
                  zoomOnPinch
                  // 自定义节点分批测量，等首帧结束后按整张图居中。
                  onInit={flow => { requestAnimationFrame(() => void flow.fitView()); }}
                  minZoom={0.05}
                >
                  <Background gap={18} size={1} />
                  <Controls showInteractive={false} />
                </ReactFlow>
              </CatalogContext.Provider>
            </div>
          </>
        ) : (
          <Empty description="暂无可预览的工作流">
            <Button onClick={() => void loadAll()}>重新加载</Button>
          </Empty>
        )}
      </div>
    );
  }

  const normalizedPaletteQuery = paletteQuery.trim().toLowerCase();
  const gridTemplateColumns = `${leftOpen ? '256px' : '0px'} minmax(0, 1fr) ${rightOpen ? '336px' : '0px'}`;

  return (
    <div
      data-testid="workflow-studio-view"
      style={{
        display: 'grid',
        gridTemplateColumns,
        gap: leftOpen || rightOpen ? 10 : 0,
        height: '100%',
        minHeight: 0,
      }}
    >
      {/* ── 左栏：模板库 + 分组可搜索 Workflow 组件面板 ───────────────── */}
      <div
        style={{
          display: leftOpen ? 'flex' : 'none',
          flexDirection: 'column',
          gap: 10,
          minHeight: 0,
          overflowY: 'auto',
          padding: 10,
          borderRadius: 10,
          border: '1px solid var(--pudding-chat-border)',
          background: 'var(--pudding-chat-bg)',
        }}
      >
        <div style={{ display: 'flex', justifyContent: 'space-between', alignItems: 'center' }}>
          <Text strong style={{ fontSize: 12.5 }}>
            工作流模板库 ({definitions.length})
          </Text>
          <Button
            size="small"
            type="link"
            icon={<PlusOutlined />}
            onClick={() => loadDocumentIntoCanvas(createBlankDocument(workspaceId), 0)}
          >
            新建
          </Button>
        </div>

        <Space size={6} wrap>
          <Button size="small" onClick={() => void handleSeedBuiltin('issue')} loading={saving}>
            + Issue研发流
          </Button>
          <Button size="small" onClick={() => void handleSeedBuiltin('main')} loading={saving}>
            + 主智能体直达
          </Button>
        </Space>

        <div style={{ display: 'flex', flexDirection: 'column', gap: 6 }}>
          {definitions.length === 0 ? (
            <Empty image={Empty.PRESENTED_IMAGE_SIMPLE} description="暂无保存模板" />
          ) : (
            definitions.map((d) => {
              const active = d.graphId === doc.graphId;
              return (
                <div
                  key={d.graphId}
                  onClick={() =>
                    loadDocumentIntoCanvas(d.document, d.currentRevision, d.definitionYaml)
                  }
                  style={{
                    padding: '8px 10px',
                    borderRadius: 8,
                    cursor: 'pointer',
                    background: active
                      ? 'var(--pudding-chat-accent-soft)'
                      : 'var(--pudding-chat-surface)',
                    border: active
                      ? '1px solid var(--pudding-chat-accent)'
                      : '1px solid var(--pudding-chat-border)',
                  }}
                >
                  <div style={{ display: 'flex', justifyContent: 'space-between', alignItems: 'center', gap: 4 }}>
                    <Text strong style={{ fontSize: 12.5 }} ellipsis>
                      {d.title}
                    </Text>
                    <Space size={4}>
                      <Tag style={{ marginInlineEnd: 0, fontSize: 10 }}>v{d.currentRevision}</Tag>
                      <Popconfirm
                        title="确认删除该模板？"
                        onConfirm={(e) => {
                          e?.stopPropagation();
                          void handleDeleteDef(d.graphId);
                        }}
                      >
                        <Button
                          size="small"
                          type="text"
                          danger
                          icon={<DeleteOutlined />}
                          onClick={(e) => e.stopPropagation()}
                        />
                      </Popconfirm>
                    </Space>
                  </div>
                  <div style={{ fontSize: 11, color: 'var(--pudding-chat-text-muted)' }}>
                    {d.document.nodes.length} 组件 · {d.document.edges.length} 流向
                  </div>
                </div>
              );
            })
          )}
        </div>

        <div
          style={{
            borderTop: '1px solid var(--pudding-chat-border)',
            paddingTop: 10,
          }}
        >
          <Text strong style={{ fontSize: 12.5, display: 'block', marginBottom: 6 }}>
            Workflow 组件库 ({COMPONENT_PALETTE.length})
          </Text>
          <Input
            size="small"
            allowClear
            placeholder="搜索分类器/代码/HTTP/计数器…"
            value={paletteQuery}
            onChange={(e) => setPaletteQuery(e.target.value)}
            style={{ marginBottom: 8 }}
          />
          <div style={{ display: 'flex', flexDirection: 'column', gap: 10 }}>
            {COMPONENT_GROUPS.map((grp) => {
              const items = COMPONENT_PALETTE.filter(
                (it) =>
                  it.group === grp.key &&
                  (!normalizedPaletteQuery ||
                    it.title.toLowerCase().includes(normalizedPaletteQuery) ||
                    it.desc.toLowerCase().includes(normalizedPaletteQuery) ||
                    it.kind.toLowerCase().includes(normalizedPaletteQuery)),
              );
              if (items.length === 0) return null;
              return (
                <div key={grp.key}>
                  <div
                    style={{
                      fontSize: 11,
                      fontWeight: 600,
                      color: 'var(--pudding-chat-text-muted)',
                      marginBottom: 4,
                    }}
                  >
                    {grp.label}
                  </div>
                  <div style={{ display: 'flex', flexDirection: 'column', gap: 5 }}>
                    {items.map((item) => (
                      <button
                        key={item.kind}
                        type="button"
                        data-testid={`studio-add-${item.kind}`}
                        onClick={() => handleAddComponent(item)}
                        style={{
                          textAlign: 'left',
                          padding: '6px 9px',
                          borderRadius: 8,
                          border: '1px solid var(--pudding-chat-border)',
                          background: 'var(--pudding-chat-surface)',
                          cursor: 'pointer',
                        }}
                      >
                        <div style={{ display: 'flex', alignItems: 'center', gap: 6, color: item.color, fontWeight: 600, fontSize: 12 }}>
                          {item.icon}
                          <span>{item.title}</span>
                        </div>
                        <div style={{ fontSize: 10.5, color: 'var(--pudding-chat-text-muted)', marginTop: 2, lineHeight: 1.35 }}>
                          {item.desc}
                        </div>
                      </button>
                    ))}
                  </div>
                </div>
              );
            })}
          </div>
        </div>
      </div>

      {/* ── 中间：顶部控制栏 + React Flow 多出口画布 / YAML / JSON ────── */}
      <div
        style={{
          display: 'flex',
          flexDirection: 'column',
          minHeight: 0,
          borderRadius: 10,
          border: '1px solid var(--pudding-chat-border)',
          background: 'var(--pudding-chat-surface)',
          overflow: 'hidden',
        }}
      >
        <div
          style={{
            padding: '8px 12px',
            borderBottom: '1px solid var(--pudding-chat-border)',
            display: 'flex',
            alignItems: 'center',
            justifyContent: 'space-between',
            gap: 8,
            flexWrap: 'wrap',
          }}
        >
          <Space size={6} wrap>
            <Button
              size="small"
              icon={leftOpen ? <MenuFoldOutlined /> : <MenuUnfoldOutlined />}
              onClick={() => setLeftOpen((v) => !v)}
              title={leftOpen ? '收起组件库' : '展开组件库'}
            />
            <Input
              size="small"
              value={doc.title}
              onChange={(e) => setDoc((prev) => ({ ...prev, title: e.target.value }))}
              style={{ width: 190, fontWeight: 600 }}
              placeholder="工作流名称"
            />
            <Input
              size="small"
              value={doc.graphId}
              onChange={(e) => setDoc((prev) => ({ ...prev, graphId: e.target.value }))}
              style={{ width: 150, fontFamily: 'monospace' }}
              placeholder="graphId"
            />
            {currentRevision > 0 && <Tag color="blue" style={{ marginInlineEnd: 0 }}>v{currentRevision}</Tag>}
          </Space>

          <Space size={6} wrap>
            <Segmented
              size="small"
              value={editorMode}
              onChange={(val) => void handleModeSwitch(val as StudioEditorMode)}
              options={[
                { label: '画布', value: 'canvas' },
                { label: 'YAML', value: 'yaml' },
                { label: 'JSON', value: 'json' },
              ]}
            />
            {editorMode === 'canvas' && (
              <Button
                size="small"
                icon={<LayoutOutlined />}
                onClick={() => {
                  const stripped: PipelineGraphDocument = {
                    ...doc,
                    nodes: doc.nodes.map((n) => ({
                      ...n,
                      positionX: undefined,
                      positionY: undefined,
                    })),
                  };
                  setFlowNodes(layoutDocumentNodes(stripped));
                }}
              >
                排版
              </Button>
            )}
            <Button
              size="small"
              type="primary"
              icon={<SaveOutlined />}
              loading={saving}
              onClick={() => void handleSave()}
              data-testid="studio-save-btn"
            >
              保存新版
            </Button>
            <Button
              size="small"
              icon={rightOpen ? <MenuUnfoldOutlined /> : <MenuFoldOutlined />}
              onClick={() => setRightOpen((v) => !v)}
              title={rightOpen ? '收起属性面板' : '展开属性面板'}
            />
          </Space>
        </div>

        {codeError && (
          <div
            role="alert"
            style={{
              padding: '6px 12px',
              background: 'rgba(220,38,38,0.1)',
              color: '#dc2626',
              fontSize: 12,
              borderBottom: '1px solid rgba(220,38,38,0.25)',
            }}
          >
            契约校验错误：{codeError}
          </div>
        )}

        <div style={{ flex: 1, minHeight: 0, position: 'relative' }}>
          {editorMode === 'canvas' ? (
            <CatalogContext.Provider value={{ components, ports }}>
            <ReactFlow
              nodes={flowNodes}
              edges={flowEdges}
              nodeTypes={NODE_TYPES}
              onNodesChange={onNodesChange}
              onEdgesChange={onEdgesChange}
              onConnect={onConnect}
              onNodeClick={(_, node) => {
                setSelectedNodeId(node.id);
                setSelectedEdgeId(null);
              }}
              onEdgeClick={(_, edge) => {
                setSelectedEdgeId(edge.id);
                setSelectedNodeId(null);
              }}
              onPaneClick={() => {
                setSelectedNodeId(null);
                setSelectedEdgeId(null);
              }}
              fitView
            >
              <Background gap={18} size={1} />
              <Controls />
            </ReactFlow>
            </CatalogContext.Provider>
          ) : (
            <div style={{ height: '100%', padding: 12, display: 'flex', flexDirection: 'column', gap: 8 }}>
              <div style={{ display: 'flex', justifyContent: 'space-between', alignItems: 'center' }}>
                <Text type="secondary" style={{ fontSize: 12 }}>
                  <CodeOutlined /> 当前编辑 {editorMode.toUpperCase()} 契约（与画布 1:1 双向等价，零 eval）
                </Text>
                <Button size="small" onClick={() => void handleModeSwitch('canvas')}>
                  校验并同步到画布
                </Button>
              </div>
              <TextArea
                value={codeText}
                onChange={(e) => setCodeText(e.target.value)}
                style={{
                  flex: 1,
                  fontFamily: "'Cascadia Code', 'Fira Code', monospace",
                  fontSize: 12.5,
                  resize: 'none',
                }}
              />
            </div>
          )}
        </div>
      </div>

      {/* ── 右栏：组件 / 连线 / 全局属性检查器（可折叠） ──────────────── */}
      <div
        style={{
          display: rightOpen ? 'flex' : 'none',
          flexDirection: 'column',
          minHeight: 0,
          overflowY: 'auto',
          padding: 12,
          borderRadius: 10,
          border: '1px solid var(--pudding-chat-border)',
          background: 'var(--pudding-chat-bg)',
        }}
      >
        {selectedNode ? (
          <Space direction="vertical" size={10} style={{ width: '100%' }}>
            <div style={{ display: 'flex', justifyContent: 'space-between', alignItems: 'center' }}>
              <Text strong>组件属性：{selectedNode.nodeId}</Text>
              <Button
                size="small"
                danger
                icon={<DeleteOutlined />}
                disabled={doc.nodes.length <= 1}
                onClick={() => {
                  const delId = selectedNode.nodeId;
                  updateDocument((prev) => ({
                    ...prev,
                    nodes: prev.nodes.filter((n) => n.nodeId !== delId),
                    edges: prev.edges.filter(
                      (e) => e.fromNodeId !== delId && e.toNodeId !== delId,
                    ),
                  }));
                  setSelectedNodeId(null);
                }}
              >
                删除
              </Button>
            </div>

            <Tabs
              size="small"
              items={[
                {
                  key: 'exec',
                  label: '执行体',
                  children: (
                    <Space direction="vertical" size={8} style={{ width: '100%' }}>
                      <div>
                        <Text type="secondary" style={{ fontSize: 11.5 }}>组件标题</Text>
                        <Input
                          size="small"
                          value={selectedNode.title}
                          onChange={(e) => updateSelectedNode({ title: e.target.value })}
                        />
                      </div>
                      <div>
                        <Text type="secondary" style={{ fontSize: 11.5 }}>组件类型</Text>
                        <Select
                          size="small"
                          style={{ width: '100%' }}
                          value={selectedNode.kind}
                          onChange={(val) => updateSelectedNode({ kind: val as PipelineNodeKind })}
                          options={COMPONENT_PALETTE.map((c) => ({
                            value: c.kind,
                            label: c.title,
                          }))}
                        />
                      </div>
                      {selectedNode.kind === 'mainAgent' && (
                        <div>
                          <Text type="secondary" style={{ fontSize: 11.5 }}>目标主智能体（不选则默认主智能体）</Text>
                          <Select
                            size="small"
                            allowClear
                            style={{ width: '100%' }}
                            value={selectedNode.targetAgentId ?? undefined}
                            onChange={(val) => updateSelectedNode({ targetAgentId: val ?? null })}
                            options={agents.map((a) => ({
                              value: a.agentId,
                              label: a.displayName || a.name || a.agentId,
                            }))}
                          />
                        </div>
                      )}
                      {(selectedNode.kind === 'subAgent' ||
                        selectedNode.kind === 'mainAgent' ||
                        selectedNode.kind === 'checker') && (
                        <div>
                          <Text type="secondary" style={{ fontSize: 11.5 }}>
                            节点执行模型路由（留空则继承 Workflow 全局 / 启动参数）
                          </Text>
                          <Select
                            size="small"
                            allowClear
                            showSearch
                            optionFilterProp="label"
                            loading={loadingLlmRoutes}
                            placeholder="留空继承 Workflow 默认模型"
                            style={{ width: '100%' }}
                            value={selectedNode.agentProfile?.routeKey ?? undefined}
                            onChange={(val) =>
                              updateSelectedNode({
                                agentProfile: {
                                  templateId: selectedNode.agentProfile?.templateId ?? 'general-assistant',
                                  role: selectedNode.agentProfile?.role ?? 'worker',
                                  ...selectedNode.agentProfile,
                                  routeKey: val ?? null,
                                },
                              })
                            }
                            options={llmRouteOptions}
                          />
                        </div>
                      )}
                      {selectedNode.kind === 'eventEmit' && (
                        <div>
                          <Text type="secondary" style={{ fontSize: 11.5 }}>发射的事件类型</Text>
                          <Input
                            size="small"
                            value={selectedNode.emitEventType ?? ''}
                            onChange={(e) => updateSelectedNode({ emitEventType: e.target.value })}
                            placeholder="例如：release.ready"
                          />
                        </div>
                      )}

                      {components.find(c => c.kind === selectedNode.kind)?.dynamicPortRules
                        .filter(key => ['allowUncertain', 'enableRejectPort', 'enableErrorPort'].includes(key))
                        .map(key => (
                          <label key={key} htmlFor={fieldId + key}>
                            <Switch id={fieldId + key} size="small" checked={(selectedNode.config?.[key] ?? String(key === 'allowUncertain')) === 'true'}
                              onChange={v => updateSelectedNodeConfig(key, String(v))} />{' '}
                            {{ allowUncertain: '启用不确定出口', enableRejectPort: '启用打回出口', enableErrorPort: '启用失败出口' }[key]}
                          </label>
                        ))}
                      {selectedNode.kind === 'judge' && selectedNode.config?.allowUncertain !== 'false' && (
                        <label htmlFor={fieldId + 'threshold'}>判否上界
                          <Input id={fieldId + 'threshold'} value={selectedNode.config?.falseThreshold ?? '0.35'} onChange={e => updateSelectedNodeConfig('falseThreshold', e.target.value)} />
                        </label>
                      )}
                      <label htmlFor={fieldId + 'schema'}>结构化输出 Schema
                        <TextArea id={fieldId + 'schema'} rows={2} value={selectedNode.outputSchemaJson ?? ''}
                          onChange={e => updateSelectedNode({ outputSchemaJson: e.target.value || null })} />
                      </label>
                      <div>
                        <Text type="secondary">下游可引用的输出字段</Text>
                        {components.find(c => c.kind === selectedNode.kind)?.outputFields.map(field => (
                          <div key={field.name}><Text code copyable>{'{{outputs.' + selectedNode.nodeId + '.' + field.name + '}}'}</Text> {field.description}</div>
                        ))}
                      </div>
                      {/* ── Jev 分类器 / 打分器 / 判断器专用参数 ── */}
                      {(selectedNode.kind === 'classifier' ||
                        selectedNode.kind === 'scorer' ||
                        selectedNode.kind === 'judge') && (
                        <>
                          <div>
                            <Text type="secondary" style={{ fontSize: 11.5 }}>Jev 判定指令（instructions）</Text>
                            <TextArea
                              rows={2}
                              value={selectedNode.config?.instructions ?? ''}
                              onChange={(e) => updateSelectedNodeConfig('instructions', e.target.value)}
                            />
                          </div>
                          {selectedNode.kind === 'classifier' && (
                            <>
                              <div>
                                <Text type="secondary" style={{ fontSize: 11.5 }}>分类选项 JSON（ChoiceCriteria）</Text>
                                <TextArea
                                  rows={3}
                                  style={{ fontFamily: 'monospace', fontSize: 11.5 }}
                                  value={selectedNode.config?.choicesJson ?? '{"bug":"缺陷","feature":"新功能"}'}
                                  onChange={(e) => updateSelectedNodeConfig('choicesJson', e.target.value)}
                                />
                              </div>
                              <div>
                                <Text type="secondary" style={{ fontSize: 11.5 }}>期望通过标签（可选，不匹配走打回分支）</Text>
                                <Input
                                  size="small"
                                  value={selectedNode.config?.expectedChoice ?? ''}
                                  onChange={(e) => updateSelectedNodeConfig('expectedChoice', e.target.value)}
                                />
                              </div>
                            </>
                          )}
                          {selectedNode.kind === 'scorer' && (
                            <>
                              <div>
                                <Text type="secondary" style={{ fontSize: 11.5 }}>评分梯度 JSON（ScoreCriteria，低→高）</Text>
                                <TextArea
                                  rows={2}
                                  style={{ fontFamily: 'monospace', fontSize: 11.5 }}
                                  value={selectedNode.config?.scoreCriteriaJson ?? '["1-差","2-偏低","3-合格","4-良好","5-优秀"]'}
                                  onChange={(e) => updateSelectedNodeConfig('scoreCriteriaJson', e.target.value)}
                                />
                              </div>
                              <div>
                                <Text type="secondary" style={{ fontSize: 11.5 }}>通过分数阈值（&gt;= 放行，否则打回）</Text>
                                <Input
                                  size="small"
                                  value={selectedNode.config?.threshold ?? selectedNode.config?.passThreshold ?? ''}
                                  onChange={(e) => updateSelectedNodeConfig('threshold', e.target.value)}
                                />
                              </div>
                            </>
                          )}
                          {selectedNode.kind === 'judge' && (
                            <>
                              <div>
                                <Text type="secondary" style={{ fontSize: 11.5 }}>判为真判据（trueCriteria）</Text>
                                <Input
                                  size="small"
                                  value={selectedNode.config?.trueCriteria ?? ''}
                                  onChange={(e) => updateSelectedNodeConfig('trueCriteria', e.target.value)}
                                />
                              </div>
                              <div>
                                <Text type="secondary" style={{ fontSize: 11.5 }}>判为假判据（falseCriteria）</Text>
                                <Input
                                  size="small"
                                  value={selectedNode.config?.falseCriteria ?? ''}
                                  onChange={(e) => updateSelectedNodeConfig('falseCriteria', e.target.value)}
                                />
                              </div>
                              <div>
                                <Text type="secondary" style={{ fontSize: 11.5 }}>真值概率阈值（0..1，默认 0.65）</Text>
                                <Input
                                  size="small"
                                  value={selectedNode.config?.trueThreshold ?? '0.65'}
                                  onChange={(e) => updateSelectedNodeConfig('trueThreshold', e.target.value)}
                                />
                              </div>
                            </>
                          )}
                        </>
                      )}

                      {/* ── 计数器专用参数 ── */}
                      {selectedNode.kind === 'counter' && (
                        <>
                          <div>
                            <Text type="secondary" style={{ fontSize: 11.5 }}>计数器键名（counterKey）</Text>
                            <Input
                              size="small"
                              value={selectedNode.config?.counterKey ?? selectedNode.nodeId}
                              onChange={(e) => updateSelectedNodeConfig('counterKey', e.target.value)}
                            />
                          </div>
                          <Space style={{ width: '100%' }}>
                            <div>
                              <Text type="secondary" style={{ fontSize: 11.5 }}>上限阈值</Text>
                              <Input
                                size="small"
                                value={selectedNode.config?.maxCount ?? '3'}
                                onChange={(e) => updateSelectedNodeConfig('maxCount', e.target.value)}
                              />
                            </div>
                            <div>
                              <Text type="secondary" style={{ fontSize: 11.5 }}>步进值</Text>
                              <Input
                                size="small"
                                value={selectedNode.config?.increment ?? '1'}
                                onChange={(e) => updateSelectedNodeConfig('increment', e.target.value)}
                              />
                            </div>
                          </Space>
                        </>
                      )}

                      {/* ── Python / C# 代码执行专用参数 ── */}
                      {selectedNode.kind === 'codeExec' && (
                        <>
                          <div>
                            <Text type="secondary" style={{ fontSize: 11.5 }}>执行语言</Text>
                            <Select
                              size="small"
                              style={{ width: '100%' }}
                              value={selectedNode.config?.language ?? 'python'}
                              onChange={(val) => updateSelectedNodeConfig('language', val)}
                              options={[
                                { value: 'python', label: 'Python 脚本' },
                                { value: 'csharp', label: 'C# (.NET 10 编译执行)' },
                              ]}
                            />
                          </div>
                          <div>
                            <Text type="secondary" style={{ fontSize: 11.5 }}>代码正文（可读取上一步提供的文件）</Text>
                            <TextArea
                              rows={6}
                              style={{ fontFamily: "'Cascadia Code', monospace", fontSize: 11.5 }}
                              value={selectedNode.config?.code ?? ''}
                              onChange={(e) => updateSelectedNodeConfig('code', e.target.value)}
                            />
                          </div>
                        </>
                      )}

                      {/* ── HTTP WEB 请求专用参数 ── */}
                      {selectedNode.kind === 'httpRequest' && (
                        <>
                          <Space style={{ width: '100%' }}>
                            <Select
                              size="small"
                              style={{ width: 92 }}
                              value={selectedNode.config?.method ?? 'POST'}
                              onChange={(val) => updateSelectedNodeConfig('method', val)}
                              options={['GET', 'POST', 'PUT', 'PATCH', 'DELETE'].map((m) => ({
                                value: m,
                                label: m,
                              }))}
                            />
                            <Input
                              size="small"
                              placeholder="https://..."
                              value={selectedNode.config?.url ?? ''}
                              onChange={(e) => updateSelectedNodeConfig('url', e.target.value)}
                            />
                          </Space>
                          <div>
                            <Text type="secondary" style={{ fontSize: 11.5 }}>Headers JSON</Text>
                            <Input
                              size="small"
                              style={{ fontFamily: 'monospace', fontSize: 11.5 }}
                              value={selectedNode.config?.headersJson ?? '{}'}
                              onChange={(e) => updateSelectedNodeConfig('headersJson', e.target.value)}
                            />
                          </div>
                          <div>
                            <Text type="secondary" style={{ fontSize: 11.5 }}>Body 模板（支持 {"{{upstream}}"} / {"{{runId}}"}）</Text>
                            <TextArea
                              rows={3}
                              style={{ fontFamily: 'monospace', fontSize: 11.5 }}
                              value={selectedNode.config?.bodyTemplate ?? ''}
                              onChange={(e) => updateSelectedNodeConfig('bodyTemplate', e.target.value)}
                            />
                          </div>
                        </>
                      )}

                      {/* ── 条件分支器专用参数 ── */}
                      {selectedNode.kind === 'condition' && (
                        <>
                          <label htmlFor={fieldId + 'expression'}>条件表达式
                            <Input id={fieldId + 'expression'} value={selectedNode.config?.expression ?? ''} onChange={e => updateSelectedNodeConfig('expression', e.target.value)} />
                          </label>
                          <div>
                            <Text type="secondary" style={{ fontSize: 11.5 }}>检测字段（upstream / input / counter:键名）</Text>
                            <Input
                              size="small"
                              value={selectedNode.config?.field ?? 'upstream'}
                              onChange={(e) => updateSelectedNodeConfig('field', e.target.value)}
                            />
                          </div>
                          <Space style={{ width: '100%' }}>
                            <Select
                              size="small"
                              style={{ width: 115 }}
                              value={selectedNode.config?.operator ?? 'contains'}
                              onChange={(val) => updateSelectedNodeConfig('operator', val)}
                              options={[
                                { value: 'contains', label: '包含' },
                                { value: 'notContains', label: '不包含' },
                                { value: 'equals', label: '等于' },
                                { value: 'regex', label: '正则匹配' },
                                { value: 'gte', label: '数值 >=' },
                                { value: 'lte', label: '数值 <=' },
                              ]}
                            />
                            <Input
                              size="small"
                              placeholder="比较值"
                              value={selectedNode.config?.value ?? ''}
                              onChange={(e) => updateSelectedNodeConfig('value', e.target.value)}
                            />
                          </Space>
                        </>
                      )}

                      {/* ── 延迟等待 / 模板变换 ── */}
                      {selectedNode.kind === 'delay' && (
                        <div>
                          <Text type="secondary" style={{ fontSize: 11.5 }}>延迟秒数（1..86400）</Text>
                          <Input
                            size="small"
                            value={selectedNode.config?.delaySeconds ?? '10'}
                            onChange={(e) => updateSelectedNodeConfig('delaySeconds', e.target.value)}
                          />
                        </div>
                      )}
                      {selectedNode.kind === 'transform' && (
                        <div>
                          <Text type="secondary" style={{ fontSize: 11.5 }}>输出模板（支持 {"{{upstream}}"} / {"{{input}}"} / {"{{runId}}"}）</Text>
                          <TextArea
                            rows={4}
                            value={selectedNode.config?.template ?? '{{upstream}}'}
                            onChange={(e) => updateSelectedNodeConfig('template', e.target.value)}
                          />
                        </div>
                      )}
                      <div>
                        <Text type="secondary" style={{ fontSize: 11.5 }}>阶段目标 / 指令</Text>
                        <TextArea
                          rows={3}
                          value={selectedNode.objective}
                          onChange={(e) => updateSelectedNode({ objective: e.target.value })}
                        />
                      </div>
                      <div>
                        <Text type="secondary" style={{ fontSize: 11.5 }}>工具权限边界</Text>
                        <Select
                          size="small"
                          style={{ width: '100%' }}
                          value={selectedNode.permissionMode}
                          onChange={(val) => updateSelectedNode({ permissionMode: val })}
                          options={[
                            { value: 'readOnly', label: '只读（ReadOnly · 适合审查）' },
                            { value: 'explicitWrite', label: '显式可写（ExplicitWrite · 隔离目录内）' },
                          ]}
                        />
                      </div>
                      <div>
                        <Text type="secondary" style={{ fontSize: 11.5 }}>工作区隔离模式</Text>
                        <Select
                          size="small"
                          allowClear
                          placeholder="继承工作流默认隔离"
                          style={{ width: '100%' }}
                          value={
                            selectedNode.isolation
                              ? (normalizeIsolationMode(selectedNode.isolation.mode) as WorkspaceIsolationMode)
                              : undefined
                          }
                          onChange={(val) =>
                            updateSelectedNode({
                              isolation: val
                                ? { mode: val, fallbackMode: 'directoryWeakIsolation' }
                                : null,
                            })
                          }
                          options={[
                            { value: 'isolatePerNode', label: 'Git Worktree 独立分支' },
                            { value: 'shareSerialWorktree', label: 'Git Worktree 串行共享' },
                            { value: 'directoryWeakIsolation', label: '目录弱隔离' },
                          ]}
                        />
                      </div>
                    </Space>
                  ),
                },
                {
                  key: 'gate',
                  label: '门禁',
                  children: (
                    <Space direction="vertical" size={8} style={{ width: '100%' }}>
                      <div>
                        <Text type="secondary" style={{ fontSize: 11.5 }}>审批关卡模式</Text>
                        <Select
                          size="small"
                          style={{ width: '100%' }}
                          value={normalizeGateMode(selectedNode.approvalGateMode)}
                          onChange={(val) =>
                            updateSelectedNode({ approvalGateMode: val as PipelineApprovalGateMode })
                          }
                          options={[
                            { value: 'auto', label: '自动放行' },
                            { value: 'approveBeforeStart', label: '启动前审批' },
                            { value: 'approveBeforeHandoff', label: '交接前审批' },
                            { value: 'approveBoth', label: '双重审批' },
                          ]}
                        />
                      </div>
                      <div style={{ display: 'flex', justifyContent: 'space-between', alignItems: 'center' }}>
                        <Text style={{ fontSize: 12 }}>启用 L2 Checker 完成分类器</Text>
                        <Switch
                          size="small"
                          checked={selectedNode.completionGate?.l2Checker?.enabled ?? false}
                          onChange={(checked) =>
                            updateSelectedNode({
                              completionGate: {
                                ...selectedNode.completionGate,
                                l2Checker: {
                                  ...selectedNode.completionGate?.l2Checker,
                                  enabled: checked,
                                },
                              },
                            })
                          }
                        />
                      </div>
                      {(selectedNode.completionGate?.l2Checker?.enabled ?? false) && (
                        <div>
                          <Text type="secondary" style={{ fontSize: 11.5 }}>
                            L2 Checker 模型路由（留空继承 Workflow 默认检查器模型）
                          </Text>
                          <Select
                            size="small"
                            allowClear
                            showSearch
                            optionFilterProp="label"
                            loading={loadingLlmRoutes}
                            placeholder="留空继承 Workflow 默认检查器模型"
                            style={{ width: '100%' }}
                            value={selectedNode.completionGate?.l2Checker?.routeKey ?? undefined}
                            onChange={(val) =>
                              updateSelectedNode({
                                completionGate: {
                                  ...selectedNode.completionGate,
                                  l2Checker: {
                                    enabled: true,
                                    ...selectedNode.completionGate?.l2Checker,
                                    routeKey: val ?? null,
                                  },
                                },
                              })
                            }
                            options={llmRouteOptions}
                          />
                        </div>
                      )}
                      <div>
                        <Text type="secondary" style={{ fontSize: 11.5 }}>最大验证循环轮次</Text>
                        <InputNumber
                          size="small"
                          min={1}
                          max={10}
                          style={{ width: '100%' }}
                          value={selectedNode.completionGate?.maxVerificationLoops ?? 3}
                          onChange={(val) =>
                            updateSelectedNode({
                              completionGate: {
                                ...selectedNode.completionGate,
                                maxVerificationLoops: val ?? 3,
                              },
                            })
                          }
                        />
                      </div>
                      <div>
                        <Text type="secondary" style={{ fontSize: 11.5 }}>Checker 验收准则（Rubric）</Text>
                        <TextArea
                          rows={3}
                          value={selectedNode.completionGate?.l2Checker?.rubric ?? ''}
                          onChange={(e) =>
                            updateSelectedNode({
                              completionGate: {
                                ...selectedNode.completionGate,
                                l2Checker: {
                                  enabled: selectedNode.completionGate?.l2Checker?.enabled ?? true,
                                  ...selectedNode.completionGate?.l2Checker,
                                  rubric: e.target.value,
                                },
                              },
                            })
                          }
                          placeholder="例如：子智能体若向用户发问必须输出 NeedHuman，不得判完成"
                        />
                      </div>
                    </Space>
                  ),
                },
                {
                  key: 'hooks',
                  label: `Hook (${selectedNode.hooks?.length ?? 0})`,
                  children: (
                    <Space direction="vertical" size={8} style={{ width: '100%' }}>
                      <Button
                        size="small"
                        block
                        icon={<PlusOutlined />}
                        onClick={() => {
                          const nextHook: PipelineNodeHookSpec = {
                            hookId: `hook-${(selectedNode.hooks?.length ?? 0) + 1}`,
                            lifecycleEvent: 'onCompleted',
                            action: 'emitEvent',
                            eventType: customEvents[0]?.eventType ?? `workflow.${selectedNode.nodeId}.done`,
                            enabled: true,
                          };
                          updateSelectedNode({
                            hooks: [...(selectedNode.hooks ?? []), nextHook],
                          });
                        }}
                      >
                        添加生命周期 Hook / 事件发射
                      </Button>
                      {(selectedNode.hooks ?? []).map((hook, idx) => (
                        <div
                          key={hook.hookId}
                          style={{
                            padding: 8,
                            borderRadius: 8,
                            background: 'var(--pudding-chat-surface)',
                            border: '1px solid var(--pudding-chat-border)',
                            display: 'flex',
                            flexDirection: 'column',
                            gap: 6,
                          }}
                        >
                          <div style={{ display: 'flex', justifyContent: 'space-between', alignItems: 'center' }}>
                            <Text strong style={{ fontSize: 11.5 }}>{hook.hookId}</Text>
                            <Button
                              size="small"
                              type="text"
                              danger
                              icon={<DeleteOutlined />}
                              onClick={() =>
                                updateSelectedNode({
                                  hooks: (selectedNode.hooks ?? []).filter((_, i) => i !== idx),
                                })
                              }
                            />
                          </div>
                          <Select
                            size="small"
                            value={hook.lifecycleEvent}
                            onChange={(val) =>
                              updateSelectedNode({
                                hooks: (selectedNode.hooks ?? []).map((h, i) =>
                                  i === idx ? { ...h, lifecycleEvent: val } : h,
                                ),
                              })
                            }
                            options={[
                              { value: 'onEnter', label: '进入节点时 (onEnter)' },
                              { value: 'onCompleted', label: '完成交接时 (onCompleted)' },
                              { value: 'onRejected', label: '被审批打回时 (onRejected)' },
                              { value: 'onFailed', label: '失败熔断时 (onFailed)' },
                              { value: 'onNeedHuman', label: '等待人工时 (onNeedHuman)' },
                            ]}
                          />
                          <Input
                            size="small"
                            value={hook.eventType ?? ''}
                            onChange={(e) =>
                              updateSelectedNode({
                                hooks: (selectedNode.hooks ?? []).map((h, i) =>
                                  i === idx ? { ...h, eventType: e.target.value } : h,
                                ),
                              })
                            }
                            placeholder="发射的事件类型（如 fix.completed）"
                          />
                        </div>
                      ))}
                    </Space>
                  ),
                },
                {
                  key: 'handoff',
                  label: '交接',
                  children: (
                    <Space direction="vertical" size={8} style={{ width: '100%' }}>
                      <div>
                        <Text type="secondary" style={{ fontSize: 11.5 }}>下游上下文模式</Text>
                        <Segmented
                          size="small"
                          block
                          value={selectedNode.handoffContract?.downstreamContextMode ?? 'append'}
                          onChange={(val) =>
                            updateSelectedNode({
                              handoffContract: {
                                ...selectedNode.handoffContract,
                                downstreamContextMode: val as 'append' | 'replace',
                              },
                            })
                          }
                          options={[
                            { label: '追加 (Append)', value: 'append' },
                            { label: '覆盖 (Replace)', value: 'replace' },
                          ]}
                        />
                      </div>
                      <div>
                        <Text type="secondary" style={{ fontSize: 11.5 }}>默认下游交接提示</Text>
                        <TextArea
                          rows={4}
                          value={selectedNode.handoffContract?.defaultDownstreamPrompt ?? ''}
                          onChange={(e) =>
                            updateSelectedNode({
                              handoffContract: {
                                ...selectedNode.handoffContract,
                                defaultDownstreamPrompt: e.target.value,
                              },
                            })
                          }
                          placeholder="交给下一个节点子智能体的默认说明或验收重点…"
                        />
                      </div>
                    </Space>
                  ),
                },
              ]}
            />
          </Space>
        ) : selectedEdge ? (
          <Space direction="vertical" size={10} style={{ width: '100%' }}>
            <div style={{ display: 'flex', justifyContent: 'space-between', alignItems: 'center' }}>
              <Text strong>终态流向属性</Text>
              <Button
                size="small"
                danger
                icon={<DeleteOutlined />}
                onClick={() => {
                  const delId = selectedEdge.edgeId;
                  updateDocument((prev) => ({
                    ...prev,
                    edges: prev.edges.filter((e) => e.edgeId !== delId),
                  }));
                  setSelectedEdgeId(null);
                }}
              >
                删除连线
              </Button>
            </div>
            <Text type="secondary" style={{ fontSize: 12 }}>
              {selectedEdge.fromNodeId} ➔ {selectedEdge.toNodeId}
            </Text>
            <div>
              <Text type="secondary" style={{ fontSize: 11.5 }}>结束状态流向（Outcome）</Text>
              <Select
                size="small"
                style={{ width: '100%' }}
                value={effectivePort(selectedEdge)}
                onChange={(val) =>
                  updateSelectedEdge({
                    sourcePort: val,
                    outcome: val as PipelineEdgeOutcome,
                    condition: val === 'completed' ? 'onSuccess' : `on_${val}`,
                  })
                }
                options={(ports[selectedEdge.fromNodeId] ?? []).map(p => ({ value: p.id, label: p.label }))}
              />
            </div>
            <label htmlFor={fieldId + 'loop'}>回环重试 <Switch id={fieldId + 'loop'} checked={!!isReturnEdge(selectedEdge)}
              disabled={selectedEdge.targetPort === 'feedback' || effectivePort(selectedEdge) === 'rejected'}
              onChange={isLoopback => updateSelectedEdge({ isLoopback })} /></label>
            {isReturnEdge(selectedEdge) && (
              <div>
                <Text type="secondary" style={{ fontSize: 11.5 }}>最大回环/重试次数（防止死循环）</Text>
                <InputNumber
                  size="small"
                  min={1}
                  max={10}
                  style={{ width: '100%' }}
                  value={selectedEdge.maxRetries ?? 2}
                  onChange={(val) => updateSelectedEdge({ maxRetries: val ?? 2 })}
                />
              </div>
            )}
            <div>
              <Text type="secondary" style={{ fontSize: 11.5 }}>流向携带的交接提示模板</Text>
              <TextArea
                rows={4}
                value={selectedEdge.handoffTemplate ?? ''}
                onChange={(e) => updateSelectedEdge({ handoffTemplate: e.target.value })}
                placeholder="当沿此结束状态流向跳转时，附加给目标节点的提示词…"
              />
            </div>
          </Space>
        ) : (
          <Space direction="vertical" size={10} style={{ width: '100%' }}>
            <Text strong>Workflow 全局配置</Text>
            <div>
              <Text type="secondary" style={{ fontSize: 11.5 }}>工作流目标</Text>
              <TextArea
                rows={3}
                value={doc.objective}
                onChange={(e) => setDoc((prev) => ({ ...prev, objective: e.target.value }))}
              />
            </div>
            <div>
              <Text type="secondary" style={{ fontSize: 11.5 }}>默认执行模型（defaultNodeRouteKey）</Text>
              <Select
                size="small"
                allowClear
                showSearch
                optionFilterProp="label"
                loading={loadingLlmRoutes}
                placeholder="请选择执行节点默认模型（未选时需在启动时指定）"
                style={{ width: '100%' }}
                value={doc.defaultNodeRouteKey ?? undefined}
                onChange={(val) =>
                  setDoc((prev) => ({ ...prev, defaultNodeRouteKey: val ?? null }))
                }
                options={llmRouteOptions}
              />
            </div>
            <div>
              <Text type="secondary" style={{ fontSize: 11.5 }}>默认检查器 / 判定模型（defaultCheckerRouteKey）</Text>
              <Select
                size="small"
                allowClear
                showSearch
                optionFilterProp="label"
                loading={loadingLlmRoutes}
                placeholder={`留空则与默认执行模型一致（可选 ${INHERIT_WORKSPACE_DEFAULT_ROUTE}）`}
                style={{ width: '100%' }}
                value={doc.defaultCheckerRouteKey ?? undefined}
                onChange={(val) =>
                  setDoc((prev) => ({ ...prev, defaultCheckerRouteKey: val ?? null }))
                }
                options={llmRouteOptions}
              />
            </div>
            <div>
              <Text type="secondary" style={{ fontSize: 11.5 }}>默认工作区隔离模式</Text>
              <Select
                size="small"
                style={{ width: '100%' }}
                value={normalizeIsolationMode(doc.defaultIsolation?.mode ?? 'shareSerialWorktree')}
                onChange={(val) =>
                  setDoc((prev) => ({
                    ...prev,
                    defaultIsolation: {
                      ...prev.defaultIsolation,
                      mode: val as WorkspaceIsolationMode,
                      fallbackMode: 'directoryWeakIsolation',
                    },
                  }))
                }
                options={[
                  { value: 'isolatePerNode', label: 'Git Worktree 独立分支' },
                  { value: 'shareSerialWorktree', label: 'Git Worktree 串行共享' },
                  { value: 'directoryWeakIsolation', label: '目录弱隔离' },
                ]}
              />
            </div>
            <div style={{ fontSize: 11.5, color: 'var(--pudding-chat-text-muted)', lineHeight: 1.6 }}>
              操作提示：从任意组件右侧的彩色端口（
              <span style={{ color: '#16a34a' }}>完成</span> /{' '}
              <span style={{ color: '#ea580c' }}>打回</span> /{' '}
              <span style={{ color: '#ca8a04' }}>人工</span> /{' '}
              <span style={{ color: '#dc2626' }}>失败</span>
              ）拖拽拉线到目标节点左侧端口，即可可视化定义多终态后处理流向。
            </div>
          </Space>
        )}
      </div>
    </div>
  );
};
