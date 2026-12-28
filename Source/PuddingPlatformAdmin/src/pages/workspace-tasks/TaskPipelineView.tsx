import { ResponsiveModal as Modal } from '@/components/ResponsiveOverlay';
import { errorContent } from '@/components/RecoveryMessage';
import { systemLabel } from '@/taskPresentation';
import { useTaskNumbers } from '@/components/tasks/useTaskNumbers';
import { useTaskConflicts } from './TaskConflicts';
import {
  ApartmentOutlined,
  BranchesOutlined,
  CodeOutlined,
  MessageOutlined,
  PauseCircleOutlined,
  PlayCircleOutlined,
  PlusOutlined,
  ReloadOutlined,
  StepForwardOutlined,
  StopOutlined,
  ThunderboltOutlined,
} from '@ant-design/icons';
import {
  App,
  Button,
  Empty,
  Input,
  Segmented,
  Select,
  Space,
  Spin,
  Tag,
  Typography,
} from 'antd';
import dayjs from 'dayjs';
import React, { useCallback, useEffect, useMemo, useRef, useState } from 'react';
import { PuddingStatusBadge } from '@/components';
import type { PuddingStatusTone } from '@/components';
import {
  cancelPipelineRun,
  dispatchPipelineEvent,
  getPipelineRun,
  listPipelineDefinitions,
  listPipelineRuns,
  pausePipelineRun,
  resumePipelineRun,
  savePipelineDsl,
  seedIssueToCommitTemplate,
  startPipelineRun,
  stepPipelineRun,
  subscribePipelineRunStream,
  updatePipelineNodeGate,
} from '@/services/platform/pipelineApi';
import { PipelineNodeMonitorDrawer } from './PipelineNodeMonitorDrawer';
import {
  formatRouteDisplayLabel,
  usePipelineLlmRouteOptions,
} from '@/components/pipeline/usePipelineLlmRouteOptions';
import {
  EDGE_OUTCOME_META,
  GATE_MODE_LABELS,
  ISOLATION_LABELS,
  NODE_KIND_LABELS,
  NODE_STATUS_LABELS,
  normalizeGateMode,
  normalizeIsolationMode,
  normalizeNodeStatus,
  normalizeRunStatus,
  RUN_STATUS_LABELS,
  type PipelineApprovalGateMode,
  type TaskPipelineDefinitionRecord,
  type TaskPipelineRunRecord,
} from '@/services/platform/pipelineTypes';

const { Text } = Typography;
const { TextArea } = Input;

const DEFAULT_JS_DSL_SAMPLE = `// 声明式 JS 工作流定义（编译为不可变 JSON IR v3，安全无 eval）
export default definePipeline({
  graphId: 'custom-feature-pipeline',
  title: '需求开发与审查流水线',
  objective: '从需求分析到隔离开发、自动测试、独立审查与提交',
  defaultIsolation: {
    mode: 'shareSerialWorktree',
    fallbackMode: 'directoryWeakIsolation',
  },
  nodes: [
    {
      nodeId: 'implement',
      title: '代码处理与修复',
      kind: 'subAgent',
      objective: '在隔离目录中完成代码修复并自测',
      permissionMode: 'explicitWrite',
      approvalGateMode: 'auto',
      completionGate: {
        maxVerificationLoops: 4,
        l1Checks: [{ checkId: 'has-diff', kind: 'gitDiffNonEmpty', required: true }],
        l2Checker: { enabled: true },
      },
    },
    {
      nodeId: 'test',
      title: '测试流程节点',
      kind: 'subAgent',
      objective: '运行测试套件并验证边界场景',
      permissionMode: 'explicitWrite',
      approvalGateMode: 'auto',
    },
    {
      nodeId: 'review',
      title: '代码审查',
      kind: 'subAgent',
      objective: '独立只读审查变更质量与安全性',
      permissionMode: 'readOnly',
      approvalGateMode: 'approveBeforeHandoff',
    },
    {
      nodeId: 'commit',
      title: '提交节点',
      kind: 'tool',
      componentType: 'builtin.git.commit',
      approvalGateMode: 'approveBeforeStart',
    },
  ],
  edges: [
    { edgeId: 'e1', fromNodeId: 'implement', toNodeId: 'test' },
    { edgeId: 'e2', fromNodeId: 'test', toNodeId: 'review' },
    { edgeId: 'e3', fromNodeId: 'review', toNodeId: 'commit' },
  ],
});`;

function runTone(status: string): PuddingStatusTone {
  switch (status) {
    case 'completed':
      return 'success';
    case 'failed':
    case 'cancelled':
      return 'danger';
    case 'active':
      return 'accent';
    case 'awaitingApproval':
    case 'awaitingHumanInput':
    case 'paused':
      return 'warning';
    default:
      return 'neutral';
  }
}

export interface TaskPipelineViewProps {
  workspaceId: string;
  /** 若从某张任务卡跳转而来，优先筛选/绑定该 taskId */
  focusTaskId?: string | null;
  focusTaskTitle?: string | null;
  /** 指定优先选中的 Run ID（如从发起抽屉或事件中心跳转） */
  initialRunId?: string | null;
  onClearFocusTask?: () => void;
  /** 跳转到 Workflow 可视化编排器编辑指定模板 */
  onEditTemplateInStudio?: (graphId: string) => void;
}

/**
 * 运行与任务流拓扑视图（Workflow-First）：
 * - 顶部「待处理节点」聚合运行中的待人工回复/待审批节点；
 * - 左栏运行列表 + 右侧实时 SSE 驱动的多终态节点流拓扑；
 * - 点击任意节点进入 deepseek-ai/chat-demo 风格阶段监控、对话干预与主代理接管抽屉。
 */
export const TaskPipelineView: React.FC<TaskPipelineViewProps> = ({
  workspaceId,
  focusTaskId,
  focusTaskTitle,
  initialRunId,
  onClearFocusTask,
  onEditTemplateInStudio,
}) => {
  const { message } = App.useApp();

  const [definitions, setDefinitions] = useState<TaskPipelineDefinitionRecord[]>(
    [],
  );
  const [runs, setRuns] = useState<TaskPipelineRunRecord[]>([]);
  const [selectedRunId, setSelectedRunId] = useState<string | null>(null);
  const [selectedNodeId, setSelectedNodeId] = useState<string | null>(null);
  const [loading, setLoading] = useState(true);
  const [acting, setActing] = useState(false);

  // 新建运行弹窗
  const [startModalOpen, setStartModalOpen] = useState(false);
  const conflicts = useTaskConflicts(workspaceId, startModalOpen ? focusTaskId : null);
  const [startGraphId, setStartGraphId] = useState<string | undefined>();
  const [startTitle, setStartTitle] = useState('');
  const [startPrompt, setStartPrompt] = useState('');
  const [startNodeRouteKey, setStartNodeRouteKey] = useState<string | undefined>();
  const [startCheckerRouteKey, setStartCheckerRouteKey] = useState<string | undefined>();

  const { selectOptions: llmRouteOptions, loading: loadingLlmRoutes } =
    usePipelineLlmRouteOptions(startModalOpen);

  // DSL 编辑器弹窗（JSON / JS）
  const [dslModalOpen, setDslModalOpen] = useState(false);
  const [dslLang, setDslLang] = useState<'js' | 'json'>('js');
  const [dslSource, setDslSource] = useState(DEFAULT_JS_DSL_SAMPLE);

  // 事件触发器测试弹窗（Phase 3）
  const [triggerModalOpen, setTriggerModalOpen] = useState(false);
  const [triggerEventType, setTriggerEventType] = useState('task.created');
  const [triggerSourceKind, setTriggerSourceKind] = useState('internalDomain');
  const [triggerPayload, setTriggerPayload] = useState(
    '{\n  "issue": "修复并发状态竞态",\n  "taskType": "bugfix"\n}',
  );

  const loadAll = useCallback(async () => {
    setLoading(true);
    try {
      const [defs, runList] = await Promise.all([
        listPipelineDefinitions(workspaceId),
        listPipelineRuns(workspaceId, focusTaskId || undefined),
      ]);
      setDefinitions(defs);
      setRuns(runList);
      setSelectedRunId((prev) => {
        if (initialRunId && runList.some((r) => r.runId === initialRunId)) {
          return initialRunId;
        }
        if (prev && runList.some((r) => r.runId === prev)) return prev;
        return runList[0]?.runId ?? null;
      });
    } catch (err) {
      message.error(errorContent(err, '加载流水线失败'));
    } finally {
      setLoading(false);
    }
  }, [workspaceId, focusTaskId, initialRunId, message]);

  useEffect(() => {
    void loadAll();
  }, [loadAll]);

  useEffect(() => {
    if (initialRunId) setSelectedRunId(initialRunId);
  }, [initialRunId]);

  const activeRun = useMemo(
    () => runs.find((r) => r.runId === selectedRunId) ?? null,
    [runs, selectedRunId],
  );

  const numberFor = useTaskNumbers(workspaceId, [focusTaskId, activeRun?.taskId]);
  const runNumber = activeRun?.taskId && numberFor(activeRun.taskId);

  // 所有运行中需要我回复或审批的节点收件箱
  const attentionItems = useMemo(() => {
    const items: Array<{
      runId: string;
      runTitle: string;
      nodeId: string;
      nodeTitle: string;
      status: string;
      hint: string;
    }> = [];
    for (const r of runs) {
      for (const n of r.nodes) {
        const st = normalizeNodeStatus(n.status);
        if (
          st === 'awaitingHumanInput' ||
          st === 'awaitingStartApproval' ||
          st === 'awaitingHandoffApproval'
        ) {
          items.push({
            runId: r.runId,
            runTitle: r.title,
            nodeId: n.nodeId,
            nodeTitle: n.title,
            status: st,
            hint:
              n.lastQuestionForHuman ||
              n.lastVerificationSummary ||
              NODE_STATUS_LABELS[st] ||
              st,
          });
        }
      }
    }
    return items;
  }, [runs]);

  const replaceRun = useCallback((updated: TaskPipelineRunRecord) => {
    setRuns((prev) => {
      const idx = prev.findIndex((r) => r.runId === updated.runId);
      if (idx === -1) return [updated, ...prev];
      const next = [...prev];
      next[idx] = updated;
      return next;
    });
    setSelectedRunId(updated.runId);
  }, []);

  // 对当前选中的活跃 Run 自动建立 SSE 实时订阅
  const activeRunIdForStream = activeRun?.runId;
  const activeRunStatusForStream = activeRun ? normalizeRunStatus(activeRun.status) : '';
  useEffect(() => {
    if (!activeRunIdForStream) return;
    if (
      activeRunStatusForStream === 'completed' ||
      activeRunStatusForStream === 'cancelled'
    ) {
      return;
    }
    return subscribePipelineRunStream(workspaceId, activeRunIdForStream, replaceRun);
  }, [workspaceId, activeRunIdForStream, activeRunStatusForStream, replaceRun]);

  const selectedNode = useMemo(
    () =>
      activeRun?.nodes.find((n) => n.nodeId === selectedNodeId) ?? null,
    [activeRun, selectedNodeId],
  );

  const selectedHandoff = useMemo(
    () =>
      activeRun?.handoffs.find(
        (h) => h.fromNodeId === selectedNodeId && h.status !== 'superseded',
      ) ?? null,
    [activeRun, selectedNodeId],
  );

  const handleSeedTemplate = async () => {
    setActing(true);
    try {
      const def = await seedIssueToCommitTemplate(workspaceId);
      setDefinitions((prev) => [
        def,
        ...prev.filter((d) => d.graphId !== def.graphId),
      ]);
      message.success(`已导入经典模板「${def.title}」`);
    } catch (err) {
      message.error(errorContent(err, '导入模板失败'));
    } finally {
      setActing(false);
    }
  };

  const handleSaveDsl = async () => {
    setActing(true);
    try {
      const saved = await savePipelineDsl(workspaceId, {
        source: dslSource,
        language: dslLang,
      });
      setDefinitions((prev) => [
        saved,
        ...prev.filter((d) => d.graphId !== saved.graphId),
      ]);
      setDslModalOpen(false);
      message.success(`已编译并保存工作流「${saved.title}」v${saved.currentRevision}`);
    } catch (err) {
      message.error(errorContent(err, '工作流编译失败'));
    } finally {
      setActing(false);
    }
  };

  const launch = useRef<{ input: string; requestId: string } | null>(null);
  const handleStartRun = async () => {
    if (!startGraphId) return;
    setActing(true);
    try {
      if (!(await conflicts.beforeSubmit())) return;
      const cleanTitle = startTitle.trim() || focusTaskTitle || undefined;
      const cleanPrompt = startPrompt.trim() || undefined;
      const inputPayload: Record<string, unknown> = {};
      if (focusTaskId) inputPayload.taskId = focusTaskId;
      if (cleanTitle) inputPayload.title = cleanTitle;
      if (cleanPrompt) inputPayload.initialPrompt = cleanPrompt;
      const body = {
        graphId: startGraphId,
        taskId: focusTaskId || undefined,
        title: cleanTitle,
        initialPrompt: cleanPrompt,
        inputPayloadJson:
          Object.keys(inputPayload).length > 0
            ? JSON.stringify(inputPayload)
            : undefined,
        defaultNodeRouteKey: startNodeRouteKey || undefined,
        defaultCheckerRouteKey: startCheckerRouteKey || undefined,
      };
      const input = JSON.stringify([workspaceId, body]);
      if (launch.current?.input !== input)
        launch.current = { input, requestId: crypto.randomUUID() };
      const created = await startPipelineRun(workspaceId, {
        ...body,
        requestId: launch.current.requestId,
      }, 'inline');
      launch.current = null;
      replaceRun(created);
      setStartModalOpen(false);
      setStartTitle('');
      setStartPrompt('');
      setStartNodeRouteKey(undefined);
      setStartCheckerRouteKey(undefined);
      message.success('流水线实例已创建');
    } catch (err) {
      const conflict = (err as {
        response?: {
          data?: { code?: string; message?: string; ownerKind?: string; executionId?: string };
        };
      })?.response?.data;
      if (conflict?.code === 'task_owned' && conflict.ownerKind === 'pipeline' && conflict.executionId) {
        const existing = await getPipelineRun(workspaceId, conflict.executionId).catch(() => null);
        if (existing) {
          replaceRun(existing);
          setStartModalOpen(false);
          launch.current = null;
          message.info('任务已在执行，已打开原有流水线。');
          return;
        }
      }
      message.error(errorContent(conflict?.message || (err instanceof Error ? err.message : '发起流水线失败')));
    } finally {
      setActing(false);
    }
  };

  const handleRunAction = async (
    action: 'step' | 'pause' | 'resume' | 'cancel' | 'refresh',
  ) => {
    if (!activeRun) return;
    setActing(true);
    try {
      const updated =
        action === 'step'
          ? await stepPipelineRun(workspaceId, activeRun.runId)
          : action === 'pause'
            ? await pausePipelineRun(workspaceId, activeRun.runId)
            : action === 'resume'
              ? await resumePipelineRun(workspaceId, activeRun.runId)
              : action === 'cancel'
                ? await cancelPipelineRun(workspaceId, activeRun.runId)
                : await getPipelineRun(workspaceId, activeRun.runId);
      replaceRun(updated);
      if (action === 'step') message.success('已推进一个就绪节点');
    } catch (err) {
      message.error(errorContent(err, '操作失败'));
    } finally {
      setActing(false);
    }
  };

  const handleQuickGateToggle = async (
    nodeId: string,
    mode: PipelineApprovalGateMode,
  ) => {
    if (!activeRun) return;
    try {
      const updated = await updatePipelineNodeGate(
        workspaceId,
        activeRun.runId,
        nodeId,
        mode,
      );
      replaceRun(updated);
      message.success(`节点审批模式已切换为「${GATE_MODE_LABELS[normalizeGateMode(mode)]}」`);
    } catch (err) {
      message.error(errorContent(err, '切换失败'));
    }
  };

  const handleDispatchTrigger = async () => {
    setActing(true);
    try {
      let parsedPayload: unknown = undefined;
      if (triggerPayload.trim()) {
        parsedPayload = JSON.parse(triggerPayload);
      }
      const attrs: Record<string, string> = {};
      if (
        parsedPayload &&
        typeof parsedPayload === 'object' &&
        'taskType' in parsedPayload
      ) {
        attrs.taskType = String((parsedPayload as { taskType?: unknown }).taskType ?? '');
      }
      const res = await dispatchPipelineEvent(workspaceId, {
        sourceKind: triggerSourceKind as 'internalDomain',
        sourceAdapter: 'ui_trigger_test',
        eventType: triggerEventType.trim(),
        taskId: focusTaskId || undefined,
        payload: parsedPayload,
        attributes: attrs,
      });
      setTriggerModalOpen(false);
      message.success(
        res.triggeredRunIds.length > 0
          ? `事件已路由，触发 ${res.triggeredRunIds.length} 条流水线`
          : '事件已受理（当前无匹配的启用触发器）',
      );
      await loadAll();
    } catch (err) {
      message.error(errorContent(err, '事件派发失败'));
    } finally {
      setActing(false);
    }
  };

  if (loading && runs.length === 0 && definitions.length === 0) {
    return (
      <div
        style={{
          height: '100%',
          display: 'flex',
          alignItems: 'center',
          justifyContent: 'center',
        }}
      >
        <Spin />
      </div>
    );
  }

  const activeRunStatus = activeRun ? normalizeRunStatus(activeRun.status) : '';

  return (
    <div
      data-testid="task-pipeline-view"
      style={{
        display: 'grid',
        gridTemplateColumns: '280px minmax(0, 1fr)',
        gap: 12,
        height: '100%',
        minHeight: 0,
      }}
    >
      {/* ── 左侧：流水线实例列表与工作流定义入口 ────────────────────────── */}
      <div
        style={{
          display: 'flex',
          flexDirection: 'column',
          minHeight: 0,
          borderRadius: 10,
          border: '1px solid var(--pudding-chat-border)',
          background: 'var(--pudding-chat-bg)',
          padding: 10,
          gap: 8,
        }}
      >
        {focusTaskId && (
          <div
            style={{
              padding: '6px 8px',
              borderRadius: 6,
              background: 'var(--pudding-chat-accent-soft)',
              fontSize: 12,
              display: 'flex',
              alignItems: 'center',
              justifyContent: 'space-between',
              gap: 6,
            }}
          >
            <span style={{ overflow: 'hidden', textOverflow: 'ellipsis', whiteSpace: 'nowrap' }}>
              {[numberFor(focusTaskId), focusTaskTitle].filter(Boolean).join(' ') || '当前任务'}
            </span>
            {onClearFocusTask && (
              <Button type="link" size="small" style={{ padding: 0 }} onClick={onClearFocusTask}>
                全部
              </Button>
            )}
          </div>
        )}

        <Space direction="vertical" size={6} style={{ width: '100%' }}>
          <Button
            type="primary"
            block
            icon={<PlusOutlined />}
            onClick={() => {
              const firstDef = definitions[0];
              setStartGraphId(firstDef?.graphId);
              setStartNodeRouteKey(
                firstDef?.document?.defaultNodeRouteKey ?? undefined,
              );
              setStartCheckerRouteKey(
                firstDef?.document?.defaultCheckerRouteKey ?? undefined,
              );
              setStartTitle(focusTaskTitle ?? '');
              setStartModalOpen(true);
            }}
            data-testid="pipeline-start-btn"
          >
            发起任务流水线
          </Button>
          <Space size={6} style={{ width: '100%' }}>
            <Button
              size="small"
              icon={<ApartmentOutlined />}
              loading={acting}
              onClick={() => void handleSeedTemplate()}
              style={{ flex: 1 }}
            >
              经典模板
            </Button>
            <Button
              size="small"
              icon={<CodeOutlined />}
              onClick={() => setDslModalOpen(true)}
              style={{ flex: 1 }}
            >
              JS/JSON 编排
            </Button>
          </Space>
          <Button
            size="small"
            block
            icon={<ThunderboltOutlined />}
            onClick={() => setTriggerModalOpen(true)}
          >
            模拟事件/Webhook 触发
          </Button>
        </Space>

        <div
          style={{
            fontSize: 11.5,
            color: 'var(--pudding-chat-text-caption)',
            display: 'flex',
            justifyContent: 'space-between',
            paddingTop: 4,
          }}
        >
          <span>流水线运行实例 ({runs.length})</span>
          <span>工作流定义 ({definitions.length})</span>
        </div>

        <div style={{ flex: 1, overflowY: 'auto', minHeight: 0, display: 'flex', flexDirection: 'column', gap: 6 }}>
          {runs.length === 0 ? (
            <Empty
              image={Empty.PRESENTED_IMAGE_SIMPLE}
              description="暂无运行中流水线，可先导入经典模板或编写 JS/JSON 工作流"
              style={{ marginTop: 24 }}
            />
          ) : (
            runs.map((r) => {
              const st = normalizeRunStatus(r.status);
              const doneCount = r.nodes.filter(
                (n) => normalizeNodeStatus(n.status) === 'completed',
              ).length;
              const selected = r.runId === selectedRunId;
              return (
                <button
                  key={r.runId}
                  type="button"
                  onClick={() => setSelectedRunId(r.runId)}
                  style={{
                    textAlign: 'left',
                    width: '100%',
                    padding: '9px 10px',
                    borderRadius: 8,
                    border: selected
                      ? '1px solid var(--pudding-chat-accent)'
                      : '1px solid var(--pudding-chat-border)',
                    background: selected
                      ? 'var(--pudding-chat-accent-soft)'
                      : 'var(--pudding-chat-surface)',
                    cursor: 'pointer',
                  }}
                >
                  <div
                    style={{
                      fontSize: 13,
                      fontWeight: 600,
                      color: 'var(--pudding-chat-text)',
                      marginBottom: 4,
                      overflow: 'hidden',
                      textOverflow: 'ellipsis',
                      whiteSpace: 'nowrap',
                    }}
                  >
                    {r.title}
                  </div>
                  <div
                    style={{
                      display: 'flex',
                      alignItems: 'center',
                      justifyContent: 'space-between',
                      gap: 6,
                      fontSize: 11.5,
                    }}
                  >
                    <PuddingStatusBadge tone={runTone(st)}>
                      {RUN_STATUS_LABELS[st] ?? st}
                    </PuddingStatusBadge>
                    <span style={{ color: 'var(--pudding-chat-text-subtle)' }}>
                      {doneCount}/{r.nodes.length} 节点
                    </span>
                  </div>
                </button>
              );
            })
          )}
        </div>
      </div>

      {/* ── 右侧：交互式流水线节点连线图与运行控制 ───────────────────────── */}
      <div
        style={{
          display: 'flex',
          flexDirection: 'column',
          minHeight: 0,
          borderRadius: 10,
          border: '1px solid var(--pudding-chat-border)',
          background: 'var(--pudding-chat-bg)',
          overflow: 'hidden',
        }}
      >
        {!activeRun ? (
          <div
            style={{
              flex: 1,
              display: 'flex',
              flexDirection: 'column',
              alignItems: 'center',
              justifyContent: 'center',
              gap: 10,
              padding: 24,
            }}
          >
            <Empty description="选择或发起一条任务流水线，查看节点拓扑并进入任意阶段与子智能体对话" />
          </div>
        ) : (
          <>
            {/* 顶部运行控制条 */}
            <div
              style={{
                display: 'flex',
                alignItems: 'center',
                justifyContent: 'space-between',
                flexWrap: 'wrap',
                gap: 8,
                padding: '10px 14px',
                background: 'var(--pudding-chat-surface)',
                borderBottom: '1px solid var(--pudding-chat-border)',
              }}
            >
              <Space size={8} wrap>
                <Text strong style={{ fontSize: 14.5 }}>
                  {activeRun.title}
                </Text>
                <PuddingStatusBadge tone={runTone(activeRunStatus)}>
                  {RUN_STATUS_LABELS[activeRunStatus] ?? activeRunStatus}
                </PuddingStatusBadge>
                <Tag style={{ marginInlineEnd: 0 }}>{activeRun.graphId}</Tag>
                {(activeRun.defaultNodeRouteKey ||
                  activeRun.definition?.defaultNodeRouteKey) && (
                  <Tag color="geekblue" style={{ marginInlineEnd: 0 }}>
                    模型：
                    {formatRouteDisplayLabel(
                      activeRun.defaultNodeRouteKey ||
                        activeRun.definition?.defaultNodeRouteKey,
                    )}
                  </Tag>
                )}
                {runNumber && (
                  <Tag color="blue" style={{ marginInlineEnd: 0 }}>
                    任务 {runNumber}
                  </Tag>
                )}
              </Space>

              <Space size={6} wrap>
                <Button
                  size="small"
                  type="primary"
                  icon={<StepForwardOutlined />}
                  loading={acting}
                  onClick={() => void handleRunAction('step')}
                  data-testid="pipeline-step-btn"
                >
                  推进就绪节点
                </Button>
                {activeRunStatus === 'paused' ? (
                  <Button
                    size="small"
                    icon={<PlayCircleOutlined />}
                    loading={acting}
                    onClick={() => void handleRunAction('resume')}
                  >
                    恢复
                  </Button>
                ) : (
                  <Button
                    size="small"
                    icon={<PauseCircleOutlined />}
                    loading={acting}
                    onClick={() => void handleRunAction('pause')}
                  >
                    暂停
                  </Button>
                )}
                <Button
                  size="small"
                  danger
                  icon={<StopOutlined />}
                  loading={acting}
                  onClick={() => void handleRunAction('cancel')}
                  title="只停止本次工作流，任务保持开放"
                >
                  停止执行
                </Button>
                {onEditTemplateInStudio && (
                  <Button
                    size="small"
                    icon={<ApartmentOutlined />}
                    onClick={() => onEditTemplateInStudio(activeRun.graphId)}
                  >
                    在编排器编辑模板
                  </Button>
                )}
                <Button
                  size="small"
                  icon={<ReloadOutlined />}
                  loading={acting}
                  onClick={() => void handleRunAction('refresh')}
                />
              </Space>
            </div>

            {/* 待处理节点提示条（聚合所有 NeedHuman / 待审批节点） */}
            {attentionItems.length > 0 && (
              <div
                data-testid="pipeline-attention-inbox"
                style={{
                  padding: '8px 14px',
                  borderBottom: '1px solid var(--pudding-chat-border)',
                  background:
                    'color-mix(in srgb, var(--pudding-status-warning) 10%, var(--pudding-chat-surface))',
                  display: 'flex',
                  alignItems: 'center',
                  gap: 8,
                  flexWrap: 'wrap',
                  fontSize: 12,
                }}
              >
                <Tag color="orange" style={{ marginInlineEnd: 0, fontWeight: 600 }}>
                  待处理节点 ({attentionItems.length})
                </Tag>
                {attentionItems.slice(0, 3).map((item) => (
                  <Button
                    key={`${item.runId}:${item.nodeId}`}
                    size="small"
                    onClick={() => {
                      setSelectedRunId(item.runId);
                      setSelectedNodeId(item.nodeId);
                    }}
                  >
                    {item.nodeTitle} · {NODE_STATUS_LABELS[item.status] ?? '状态待核对'}
                  </Button>
                ))}
              </div>
            )}

            {/* 交互式节点流拓扑画布 */}
            <div
              style={{
                flex: 1,
                overflow: 'auto',
                padding: '20px 18px',
                display: 'flex',
                flexDirection: 'column',
                gap: 16,
              }}
            >
              <div
                style={{
                  display: 'flex',
                  alignItems: 'stretch',
                  gap: 0,
                  overflowX: 'auto',
                  paddingBottom: 8,
                }}
              >
                {activeRun.nodes.map((node, idx) => {
                  const st = normalizeNodeStatus(node.status);
                  const gate = normalizeGateMode(node.approvalGateMode);
                  const iso = normalizeIsolationMode(node.effectiveIsolationMode);
                  const handoff = activeRun.handoffs.find(
                    (h) => h.fromNodeId === node.nodeId && h.status !== 'superseded',
                  );
                  const needsAttention =
                    st === 'awaitingHumanInput' ||
                    st === 'awaitingStartApproval' ||
                    st === 'awaitingHandoffApproval';

                  return (
                    <React.Fragment key={node.nodeId}>
                      <div
                        data-testid={`pipeline-node-${node.nodeId}`}
                        style={{
                          width: 248,
                          minWidth: 248,
                          flexShrink: 0,
                          borderRadius: 10,
                          background: 'var(--pudding-chat-surface)',
                          border: needsAttention
                            ? '1.5px solid var(--pudding-status-warning)'
                            : st === 'completed'
                              ? '1.5px solid var(--pudding-status-success)'
                              : st === 'failed'
                                ? '1.5px solid var(--pudding-chat-danger)'
                                : '1px solid var(--pudding-chat-border)',
                          padding: 12,
                          display: 'flex',
                          flexDirection: 'column',
                          gap: 8,
                          boxShadow: 'var(--pudding-chat-shadow-sm)',
                        }}
                      >
                        <div
                          style={{
                            display: 'flex',
                            alignItems: 'center',
                            justifyContent: 'space-between',
                            gap: 6,
                          }}
                        >
                          <Tag
                            color={
                              node.kind === 'mainAgent'
                                ? 'purple'
                                : node.kind === 'tool'
                                  ? 'cyan'
                                  : node.kind === 'humanGate'
                                    ? 'orange'
                                    : 'blue'
                            }
                            style={{ marginInlineEnd: 0, fontSize: 11 }}
                          >
                            #{idx + 1} · {NODE_KIND_LABELS[node.kind] ?? '其他步骤'}
                          </Tag>
                          <PuddingStatusBadge tone={runTone(st === 'completed' ? 'completed' : st === 'failed' ? 'failed' : needsAttention ? 'awaitingApproval' : st === 'running' || st === 'ready' ? 'active' : 'paused')}>
                            {NODE_STATUS_LABELS[st] ?? st}
                          </PuddingStatusBadge>
                        </div>

                        <div
                          style={{
                            fontSize: 14,
                            fontWeight: 600,
                            color: 'var(--pudding-chat-text)',
                          }}
                        >
                          {node.title}
                        </div>

                        <div
                          style={{
                            display: 'flex',
                            flexWrap: 'wrap',
                            gap: 4,
                            fontSize: 11.5,
                          }}
                        >
                          {iso && (
                            <Tag style={{ marginInlineEnd: 0, fontSize: 11 }}>
                              <BranchesOutlined /> {ISOLATION_LABELS[iso] ?? iso}
                            </Tag>
                          )}
                          {node.verificationLoopCount > 0 && (
                            <Tag color="blue" style={{ marginInlineEnd: 0, fontSize: 11 }}>
                              Loop {node.verificationLoopCount}
                            </Tag>
                          )}
                          {handoff && (
                            <Tag color="green" style={{ marginInlineEnd: 0, fontSize: 11 }}>
                              Handoff v{handoff.version}
                            </Tag>
                          )}
                        </div>

                        {node.lastQuestionForHuman && (
                          <div
                            style={{
                              fontSize: 11.5,
                              padding: '6px 8px',
                              borderRadius: 6,
                              background: 'color-mix(in srgb, var(--pudding-status-warning) 12%, transparent)',
                              color: 'var(--pudding-chat-text)',
                            }}
                          >
                            提问：{node.lastQuestionForHuman}
                          </div>
                        )}

                        {/* 多终态出口流向标签（如打回重做 / 失败交主代理） */}
                        {activeRun.definition?.edges
                          .filter(
                            (e) =>
                              e.fromNodeId === node.nodeId &&
                              e.outcome &&
                              e.outcome !== 'completed',
                          )
                          .map((e) => {
                            const meta =
                              EDGE_OUTCOME_META[e.outcome ?? 'custom'] ??
                              EDGE_OUTCOME_META.custom;
                            return (
                              <div
                                key={e.edgeId}
                                style={{
                                  fontSize: 11,
                                  color: meta.color,
                                  padding: '2px 6px',
                                  borderRadius: 4,
                                  border: `1px dashed ${meta.color}`,
                                }}
                              >
                                {meta.label} ➔ {e.toNodeId}
                              </div>
                            );
                          })}

                        <div
                          style={{
                            display: 'flex',
                            alignItems: 'center',
                            justifyContent: 'space-between',
                            gap: 6,
                            marginTop: 'auto',
                            paddingTop: 6,
                            borderTop: '1px solid color-mix(in srgb, var(--pudding-chat-border) 60%, transparent)',
                          }}
                        >
                          <Select
                            size="small"
                            value={gate}
                            style={{ width: 108 }}
                            onChange={(val) =>
                              void handleQuickGateToggle(
                                node.nodeId,
                                val as PipelineApprovalGateMode,
                              )
                            }
                            options={[
                              { value: 'auto', label: '自动放行' },
                              { value: 'approveBeforeStart', label: '启动审批' },
                              { value: 'approveBeforeHandoff', label: '交接审批' },
                              { value: 'approveBoth', label: '双重审批' },
                            ]}
                          />
                          <Button
                            size="small"
                            type={needsAttention ? 'primary' : 'default'}
                            icon={<MessageOutlined />}
                            onClick={() => setSelectedNodeId(node.nodeId)}
                            data-testid={`pipeline-open-node-${node.nodeId}`}
                          >
                            {needsAttention ? '去处理' : '监控/对话'}
                          </Button>
                        </div>
                      </div>

                      {idx < activeRun.nodes.length - 1 && (
                        <div
                          style={{
                            width: 44,
                            flexShrink: 0,
                            display: 'flex',
                            alignItems: 'center',
                            justifyContent: 'center',
                          }}
                          aria-hidden="true"
                        >
                          <svg aria-hidden="true" width="44" height="24" viewBox="0 0 44 24">
                            <line
                              x1="2"
                              y1="12"
                              x2="34"
                              y2="12"
                              stroke="var(--pudding-chat-border-strong)"
                              strokeWidth="2"
                            />
                            <polygon
                              points="32,7 42,12 32,17"
                              fill="var(--pudding-chat-border-strong)"
                            />
                          </svg>
                        </div>
                      )}
                    </React.Fragment>
                  );
                })}
              </div>

              {/* 流水线事件审计时间线（紧凑） */}
              {activeRun.events.length > 0 && (
                <div
                  style={{
                    padding: '10px 14px',
                    borderRadius: 10,
                    border: '1px solid var(--pudding-chat-border)',
                    background: 'var(--pudding-chat-surface)',
                  }}
                >
                  <Text strong style={{ fontSize: 12.5 }}>
                    流水线事件流（最近 {Math.min(activeRun.events.length, 10)} 条）
                  </Text>
                  <div
                    style={{
                      marginTop: 8,
                      display: 'flex',
                      flexDirection: 'column',
                      gap: 4,
                      fontSize: 12,
                    }}
                  >
                    {activeRun.events.slice(-10).reverse().map((ev) => (
                      <div
                        key={ev.eventId}
                        style={{
                          display: 'flex',
                          gap: 8,
                          color: 'var(--pudding-chat-text-muted)',
                        }}
                      >
                        <span style={{ fontVariantNumeric: 'tabular-nums', minWidth: 68 }}>
                          {dayjs(ev.occurredAtUtc).format('HH:mm:ss')}
                        </span>
                        <Tag style={{ marginInlineEnd: 0, fontSize: 11 }}>
                          {systemLabel(ev.eventType)}
                        </Tag>
                        <span style={{ color: 'var(--pudding-chat-text)' }}>
                          {ev.summary}
                        </span>
                      </div>
                    ))}
                  </div>
                </div>
              )}
            </div>
          </>
        )}
      </div>

      {/* ── 单阶段 Agent 监控与对话抽屉（参考 deepseek-ai/chat-demo） ───── */}
      <PipelineNodeMonitorDrawer
        open={selectedNode !== null}
        workspaceId={workspaceId}
        run={activeRun}
        node={selectedNode}
        handoff={selectedHandoff}
        onClose={() => setSelectedNodeId(null)}
        onRunUpdated={replaceRun}
      />

      {/* ── 发起流水线弹窗 ──────────────────────────────────────────────── */}
      <Modal
        title="发起任务流水线"
        open={startModalOpen}
        onCancel={() => setStartModalOpen(false)}
        onOk={() => void handleStartRun()}
        okText="创建并启动"
        okButtonProps={{ disabled: !startGraphId || conflicts.disabled }}
        confirmLoading={acting}
      >
        <Space direction="vertical" style={{ width: '100%' }} size={10}>
          {conflicts.warning(true)}
          <div>
            <Text>选择工作流定义</Text>
            <Select
              style={{ width: '100%', marginTop: 4 }}
              placeholder="请先导入经典模板或编写工作流"
              value={startGraphId}
              onChange={(gid) => {
                setStartGraphId(gid);
                const matched = definitions.find((d) => d.graphId === gid);
                setStartNodeRouteKey(
                  matched?.document?.defaultNodeRouteKey ?? undefined,
                );
                setStartCheckerRouteKey(
                  matched?.document?.defaultCheckerRouteKey ?? undefined,
                );
              }}
              options={definitions.map((d) => ({
                value: d.graphId,
                label: `${d.title} (${d.graphId} · v${d.currentRevision})`,
              }))}
            />
          </div>
          <div>
            <Text>执行节点默认模型（可覆盖模板默认）</Text>
            <Select
              allowClear
              showSearch
              optionFilterProp="label"
              loading={loadingLlmRoutes}
              style={{ width: '100%', marginTop: 4 }}
              placeholder="选择 provider/model 或「继承工作区默认主智能体模型」"
              value={startNodeRouteKey}
              onChange={(val) => setStartNodeRouteKey(val || undefined)}
              options={llmRouteOptions}
            />
          </div>
          <div>
            <Text>检查器 / 判定模型（可选，留空同执行模型）</Text>
            <Select
              allowClear
              showSearch
              optionFilterProp="label"
              loading={loadingLlmRoutes}
              style={{ width: '100%', marginTop: 4 }}
              placeholder="留空复用执行模型"
              value={startCheckerRouteKey}
              onChange={(val) => setStartCheckerRouteKey(val || undefined)}
              options={llmRouteOptions}
            />
          </div>
          <div>
            <Text>运行标题（可选）</Text>
            <Input
              style={{ marginTop: 4 }}
              value={startTitle}
              onChange={(e) => setStartTitle(e.target.value)}
              placeholder="例如：修复 ApprovalController 鉴权漏洞"
            />
          </div>
          <div>
            <Text>初始需求上下文 / 交付指令（可选）</Text>
            <TextArea
              rows={3}
              style={{ marginTop: 4 }}
              value={startPrompt}
              onChange={(e) => setStartPrompt(e.target.value)}
              placeholder="输入给首节点的背景描述或复现步骤…"
            />
          </div>
        </Space>
      </Modal>

      {/* ── JS / JSON 声明式工作流 DSL 编辑器弹窗 ───────────────────────── */}
      <Modal
        title="自定义工作流（JSON / JS 声明式 DSL）"
        open={dslModalOpen}
        width={760}
        onCancel={() => setDslModalOpen(false)}
        onOk={() => void handleSaveDsl()}
        okText="编译并保存为新 Revision"
        confirmLoading={acting}
      >
        <Space direction="vertical" style={{ width: '100%' }} size={10}>
          <div style={{ display: 'flex', justifyContent: 'space-between', alignItems: 'center' }}>
            <Text type="secondary" style={{ fontSize: 12 }}>
              声明式 JS/JSON 会经由 Core 编译器校验并规范化为不可变 JSON IR v3（零 eval 安全隔离）。
            </Text>
            <Segmented
              size="small"
              value={dslLang}
              onChange={(val) => setDslLang(val as 'js' | 'json')}
              options={[
                { label: 'JS DSL', value: 'js' },
                { label: 'JSON IR', value: 'json' },
              ]}
            />
          </div>
          <TextArea
            rows={16}
            value={dslSource}
            onChange={(e) => setDslSource(e.target.value)}
            style={{
              fontFamily: "'Cascadia Code', 'Fira Code', 'JetBrains Mono', monospace",
              fontSize: 12.5,
            }}
          />
        </Space>
      </Modal>

      {/* ── 多源事件 / Webhook 触发器测试弹窗 ───────────────────────────── */}
      <Modal
        title="派发触发事件（Webhook / 渠道 / 内部事件）"
        open={triggerModalOpen}
        onCancel={() => setTriggerModalOpen(false)}
        onOk={() => void handleDispatchTrigger()}
        okText="派发事件"
        confirmLoading={acting}
      >
        <Space direction="vertical" style={{ width: '100%' }} size={10}>
          <Space size={8} style={{ width: '100%' }}>
            <Select
              style={{ width: 160 }}
              value={triggerSourceKind}
              onChange={setTriggerSourceKind}
              options={[
                { value: 'internalDomain', label: '内部领域事件' },
                { value: 'webhook', label: 'Webhook / GitHub' },
                { value: 'channel', label: '多渠道 (MQTT/Mail)' },
                { value: 'message', label: '消息事件' },
                { value: 'explicitCommand', label: '显式命令事件' },
              ]}
            />
            <Input
              value={triggerEventType}
              onChange={(e) => setTriggerEventType(e.target.value)}
              placeholder="事件类型，如 task.created"
              style={{ flex: 1 }}
            />
          </Space>
          <TextArea
            rows={5}
            value={triggerPayload}
            onChange={(e) => setTriggerPayload(e.target.value)}
            style={{
              fontFamily: "'Cascadia Code', 'Fira Code', 'JetBrains Mono', monospace",
              fontSize: 12,
            }}
          />
        </Space>
      </Modal>
    </div>
  );
};

export default TaskPipelineView;
