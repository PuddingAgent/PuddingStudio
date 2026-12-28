import { useViewportMode } from '@/hooks/useViewportMode';
import { ResponsiveDrawer as Drawer } from '@/components/ResponsiveOverlay';
import { errorContent } from '@/components/RecoveryMessage';
import {
  ApartmentOutlined,
  BranchesOutlined,
  PlusOutlined,
  RobotOutlined,
  RocketOutlined,
  ThunderboltOutlined,
} from '@ant-design/icons';
import {
  App,
  Button,
  Input,
  Radio,
  Segmented,
  Select,
  Space,
  Spin,
  Tag,
  Typography,
} from 'antd';
import React, { useEffect, useMemo, useState } from 'react';
import {
  createTask,
  type WorkspaceAgentDto,
} from '@/services/platform/api';
import {
  listPipelineDefinitions,
  seedIssueToCommitTemplate,
  seedMainAgentDirectTemplate,
  startPipelineRun,
} from '@/services/platform/pipelineApi';
import {
  EDGE_OUTCOME_META,
  GATE_MODE_LABELS,
  NODE_KIND_LABELS,
  normalizeGateMode,
  type TaskPipelineDefinitionRecord,
  type TaskPipelineRunRecord,
} from '@/services/platform/pipelineTypes';
import { useTaskBoardStyles } from './styles';
import { TaskMarkdown } from './TaskMarkdown';
import type { TaskDto, TaskPriorityWire } from './types';
import {
  formatRouteDisplayLabel,
  usePipelineLlmRouteOptions,
} from '@/components/pipeline/usePipelineLlmRouteOptions';

const { Text } = Typography;
const { TextArea } = Input;

export interface WorkflowLaunchDrawerProps {
  open: boolean;
  workspaceId: string;
  agents: WorkspaceAgentDto[];
  onClose: () => void;
  onOpenStudio: () => void;
  onLaunched: (result: {
    task: TaskDto;
    run?: TaskPipelineRunRecord | null;
  }) => void;
}

/**
 * 全新「发起任务 / Workflow」抽屉（Workflow-First 范式）：
 * - 默认以「Workflow 模板 + 节点派生子代理」作为任务执行主体；
 * - 显式保留「直达主代理（单步任务）」模板，将轻量任务路由给主代理；
 * - 实时预览所选模板的组件链路、隔离与多终态后处理流向。
 */
export const WorkflowLaunchDrawer: React.FC<WorkflowLaunchDrawerProps> = ({
  open,
  workspaceId,
  agents,
  onClose,
  onOpenStudio,
  onLaunched,
}) => {
  const { message } = App.useApp();
  const { styles } = useTaskBoardStyles();
  const mobile = useViewportMode() === 'mobile';

  const [definitions, setDefinitions] = useState<TaskPipelineDefinitionRecord[]>(
    [],
  );
  const [loadingDefs, setLoadingDefs] = useState(false);
  const [selectedGraphId, setSelectedGraphId] = useState<string>('');
  const [launchMode, setLaunchMode] = useState<'workflow' | 'mainAgentDirect'>(
    'workflow',
  );
  const [targetMainAgentId, setTargetMainAgentId] = useState<
    string | undefined
  >();

  const [title, setTitle] = useState('');
  const [description, setDescription] = useState('');
  const [descTab, setDescTab] = useState<'edit' | 'preview'>('edit');
  const [acceptanceCriteria, setAcceptanceCriteria] = useState('');
  const [priority, setPriority] = useState<TaskPriorityWire>('p2');
  const [startImmediately, setStartImmediately] = useState(true);
  const [defaultNodeRouteKey, setDefaultNodeRouteKey] = useState<
    string | undefined
  >();
  const [defaultCheckerRouteKey, setDefaultCheckerRouteKey] = useState<
    string | undefined
  >();
  const [submitting, setSubmitting] = useState(false);

  const { selectOptions: llmRouteOptions, loading: loadingLlmRoutes } =
    usePipelineLlmRouteOptions(open);

  const loadDefinitions = async () => {
    setLoadingDefs(true);
    try {
      const defs = await listPipelineDefinitions(workspaceId);
      setDefinitions(defs);
      if (defs.length > 0 && !defs.some((d) => d.graphId === selectedGraphId)) {
        const preferred =
          defs.find((d) => d.graphId !== 'template-main-agent-direct') ??
          defs[0];
        setSelectedGraphId(preferred.graphId);
      }
    } catch {
      setDefinitions([]);
    } finally {
      setLoadingDefs(false);
    }
  };

  useEffect(() => {
    if (!open) return;
    setTitle('');
    setDescription('');
    setAcceptanceCriteria('');
    setPriority('p2');
    setDescTab('edit');
    setLaunchMode('workflow');
    setStartImmediately(true);
    void loadDefinitions();
    // eslint-disable-next-line react-hooks/exhaustive-deps
  }, [open, workspaceId]);

  const workflowDefinitions = useMemo(
    () =>
      definitions.filter(
        (d) => d.graphId !== 'template-main-agent-direct',
      ),
    [definitions],
  );

  const activeDef = useMemo(
    () => definitions.find((d) => d.graphId === selectedGraphId) ?? null,
    [definitions, selectedGraphId],
  );

  // 切换模板时自动回显该模板声明的默认执行/检查器模型路由，同时允许启动时显式覆盖
  useEffect(() => {
    if (!open) return;
    setDefaultNodeRouteKey(activeDef?.document?.defaultNodeRouteKey ?? undefined);
    setDefaultCheckerRouteKey(
      activeDef?.document?.defaultCheckerRouteKey ?? undefined,
    );
  }, [open, activeDef?.graphId, activeDef?.document?.defaultNodeRouteKey, activeDef?.document?.defaultCheckerRouteKey]);

  const enabledAgents = useMemo(
    () =>
      agents.filter((a) => a.isEnabled !== false && a.isFrozen !== true),
    [agents],
  );

  const handleSeedBuiltin = async () => {
    setLoadingDefs(true);
    try {
      const seeded = await seedIssueToCommitTemplate(workspaceId);
      await loadDefinitions();
      setSelectedGraphId(seeded.graphId);
      setLaunchMode('workflow');
      message.success('已加载经典研发流水线模板');
    } catch (err) {
      message.error(errorContent(err, '加载模板失败'));
    } finally {
      setLoadingDefs(false);
    }
  };

  const handleSubmit = async () => {
    const cleanTitle = title.trim();
    if (!cleanTitle) {
      message.warning('请输入任务标题');
      return;
    }

    setSubmitting(true);
    try {
      const initialPrompt = [
        `# 任务目标：${cleanTitle}`,
        description.trim() ? `\n## 背景与描述\n${description.trim()}` : '',
        acceptanceCriteria.trim()
          ? `\n## 验收标准\n${acceptanceCriteria.trim()}`
          : '',
      ]
        .filter(Boolean)
        .join('\n');

      // 1. 先在工作区任务账本建档
      const createdTask = await createTask(workspaceId, {
        title: cleanTitle,
        description: description.trim() || undefined,
        acceptanceCriteria: acceptanceCriteria.trim() || undefined,
        priority,
        preferredAgentId:
          launchMode === 'mainAgentDirect' ? targetMainAgentId : undefined,
        autoDispatchEnabled: launchMode === 'mainAgentDirect' && !startImmediately,
      });

      let launchedRun: TaskPipelineRunRecord | null = null;

      if (startImmediately) {
        let graphIdToRun = selectedGraphId;
        if (launchMode === 'mainAgentDirect') {
          const direct =
            definitions.find(
              (d) => d.graphId === 'template-main-agent-direct',
            ) ?? (await seedMainAgentDirectTemplate(workspaceId));
          graphIdToRun = direct.graphId;
        } else if (!graphIdToRun) {
          const seeded = await seedIssueToCommitTemplate(workspaceId);
          graphIdToRun = seeded.graphId;
        }

        launchedRun = await startPipelineRun(workspaceId, {
          graphId: graphIdToRun,
          taskId: createdTask.taskId,
          title: cleanTitle,
          initialPrompt,
          defaultNodeRouteKey: defaultNodeRouteKey || undefined,
          defaultCheckerRouteKey: defaultCheckerRouteKey || undefined,
          inputPayloadJson: JSON.stringify({
            taskId: createdTask.taskId,
            title: cleanTitle,
            description: description.trim() || undefined,
            acceptanceCriteria: acceptanceCriteria.trim() || undefined,
            initialPrompt,
            priority,
            launchMode,
            targetMainAgentId: targetMainAgentId ?? null,
          }),
        });
      }

      message.success(
        launchedRun
          ? launchMode === 'mainAgentDirect'
            ? '已创建任务并路由至主智能体工作流'
            : '已发起 Workflow 并准备派生阶段子智能体执行'
          : '任务已创建并存入待办',
      );
      onLaunched({ task: createdTask, run: launchedRun });
      onClose();
    } catch (err) {
      message.error(errorContent(err, '发起失败'));
    } finally {
      setSubmitting(false);
    }
  };

  return (
    <Drawer
      title={mobile ? '发起任务' : '发起任务 / Workflow'}
      open={open}
      onClose={onClose}
      width="min(760px, 94vw)"
      extra={
        <Space size={8}>
          <Button onClick={onClose}>取消</Button>
          <Button
            type="primary"
            icon={<RocketOutlined />}
            loading={submitting}
            disabled={!title.trim()}
            onClick={() => void handleSubmit()}
            data-testid="workflow-launch-submit"
          >
            {startImmediately ? '创建并启动' : '仅创建任务'}
          </Button>
        </Space>
      }
    >
      <div className={styles.detailRoot}>
        {/* ── 第一步：选择执行范式（Workflow 子代理协作 vs 显式路由主代理） ── */}
        <div className={styles.sectionCardSurface}>
          <div className={styles.sectionHeader}>
            <span className={styles.sectionTitle}>1. 执行方式</span>
            <Button
              type="link"
              size="small"
              icon={<ApartmentOutlined />}
              onClick={() => {
                onClose();
                onOpenStudio();
              }}
            >
              {mobile ? '查看工作流' : '前往 Workflow 编排器定制模板'}
            </Button>
          </div>

          <Segmented
            block
            value={launchMode}
            onChange={(val) =>
              setLaunchMode(val as 'workflow' | 'mainAgentDirect')
            }
            options={[
              {
                value: 'workflow',
                label: (
                  <Space size={6}>
                    <ApartmentOutlined />
                    <span>{mobile ? '工作流协作' : 'Workflow 流水线（派生子智能体协作 · 推荐）'}</span>
                  </Space>
                ),
              },
              {
                value: 'mainAgentDirect',
                label: (
                  <Space size={6}>
                    <RobotOutlined />
                    <span>{mobile ? '主智能体处理' : '路由给主智能体（单步直达处理）'}</span>
                  </Space>
                ),
              },
            ]}
          />

          {launchMode === 'workflow' ? (
            <div style={{ marginTop: 12 }}>
              {loadingDefs ? (
                <div style={{ padding: 16, textAlign: 'center' }}>
                  <Spin size="small" />
                </div>
              ) : workflowDefinitions.length === 0 ? (
                <div
                  style={{
                    padding: 14,
                    borderRadius: 8,
                    border: '1px dashed var(--pudding-chat-border-strong)',
                    display: 'flex',
                    alignItems: 'center',
                    justifyContent: 'space-between',
                    gap: 10,
                    flexWrap: 'wrap',
                  }}
                >
                  <Text type="secondary" style={{ fontSize: 12.5 }}>
                    当前工作区尚无自定义 Workflow 模板，可直接一键载入内置「Issue 收集 → 修复 → 测试 → 审查 → 提交」标准研发流。
                  </Text>
                  <Button
                    size="small"
                    type="primary"
                    icon={<PlusOutlined />}
                    onClick={() => void handleSeedBuiltin()}
                  >
                    载入经典研发模板
                  </Button>
                </div>
              ) : (
                <div
                  style={{
                    display: 'grid',
                    gridTemplateColumns: mobile ? 'minmax(0, 1fr)' : 'repeat(auto-fill, minmax(210px, 1fr))',
                    gap: 8,
                  }}
                >
                  {workflowDefinitions.map((def) => {
                    const selected = def.graphId === selectedGraphId;
                    return (
                      <button
                        key={def.graphId}
                        type="button"
                        data-testid={`launch-template-${def.graphId}`}
                        onClick={() => setSelectedGraphId(def.graphId)}
                        style={{
                          textAlign: 'left',
                          padding: '10px 12px',
                          borderRadius: 10,
                          cursor: 'pointer',
                          background: selected
                            ? 'var(--pudding-chat-accent-soft)'
                            : 'var(--pudding-chat-bg)',
                          border: selected
                            ? '1.5px solid var(--pudding-chat-accent)'
                            : '1px solid var(--pudding-chat-border)',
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
                          <Text strong style={{ fontSize: 13 }}>
                            {def.title}
                          </Text>
                          <Tag style={{ marginInlineEnd: 0, fontSize: 10.5 }}>
                            v{def.currentRevision}
                          </Tag>
                        </div>
                        <div
                          style={{
                            fontSize: 11.5,
                            color: 'var(--pudding-chat-text-muted)',
                            marginTop: 4,
                          }}
                        >
                          {def.document.nodes.length} 个组件 ·{' '}
                          {def.document.edges.length} 条流向
                        </div>
                      </button>
                    );
                  })}
                </div>
              )}

              {/* ── 内联组件链路与多终态预览 ── */}
              {activeDef && (
                <div
                  style={{
                    marginTop: 10,
                    padding: '10px 12px',
                    borderRadius: 8,
                    background: 'var(--pudding-chat-bg)',
                    border: '1px solid var(--pudding-chat-border)',
                  }}
                >
                  <div
                    style={{
                      fontSize: 11.5,
                      color: 'var(--pudding-chat-text-muted)',
                      marginBottom: 6,
                      display: 'flex',
                      justifyContent: 'space-between',
                      flexWrap: 'wrap', gap: 6, lineHeight: 1.5,
                    }}
                  >
                    <span>预览执行步骤，每一步由独立的子智能体处理。</span>
                    <span>
                      <BranchesOutlined />{' '}
                      {activeDef.document.edges.filter(
                        (e) => e.outcome && e.outcome !== 'completed',
                      ).length}{' '}
                      条异常/打回流向
                    </span>
                  </div>
                  <div
                    style={{
                      display: 'flex',
                      flexWrap: 'wrap',
                      alignItems: 'center',
                      gap: 6,
                    }}
                  >
                    {activeDef.document.nodes.map((node, idx) => (
                      <React.Fragment key={node.nodeId}>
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
                          style={{ marginInlineEnd: 0 }}
                        >
                          {idx + 1}. {node.title}（
                          {NODE_KIND_LABELS[node.kind] ?? '其他步骤'} ·{' '}
                          {GATE_MODE_LABELS[
                            normalizeGateMode(node.approvalGateMode)
                          ] ?? '自动'}
                          ）
                        </Tag>
                        {idx < activeDef.document.nodes.length - 1 && (
                          <span style={{ color: 'var(--pudding-chat-text-muted)' }}>
                            →
                          </span>
                        )}
                      </React.Fragment>
                    ))}
                  </div>
                  {activeDef.document.edges.some(
                    (e) => e.outcome && e.outcome !== 'completed',
                  ) && (
                    <div
                      style={{
                        marginTop: 6,
                        display: 'flex',
                        flexWrap: 'wrap',
                        gap: 6,
                        fontSize: 11.5,
                      }}
                    >
                      {activeDef.document.edges
                        .filter((e) => e.outcome && e.outcome !== 'completed')
                        .map((e) => {
                          const meta =
                            EDGE_OUTCOME_META[e.outcome ?? 'completed'] ??
                            EDGE_OUTCOME_META.custom;
                          return (
                            <span
                              key={e.edgeId}
                              style={{
                                color: meta.color,
                                padding: '1px 6px',
                                borderRadius: 4,
                                border: `1px dashed ${meta.color}`,
                              }}
                            >
                              {e.fromNodeId} [{meta.label}] → {e.toNodeId}
                            </span>
                          );
                        })}
                    </div>
                  )}
                </div>
              )}
            </div>
          ) : (
            <div style={{ marginTop: 12 }}>
              <Text
                type="secondary"
                style={{ display: 'block', fontSize: 12.5, marginBottom: 8 }}
              >
                该模式会使用内置单节点 <code>agent.main</code>{' '}
                工作流，直接把任务路由给指定主智能体执行（适合轻量问答或需要主智能体长期记忆的任务）。
              </Text>
              <Select
                allowClear
                showSearch
                optionFilterProp="label"
                placeholder="选择目标主智能体（不选则路由工作区默认主智能体）"
                style={{ width: '100%' }}
                value={targetMainAgentId}
                onChange={setTargetMainAgentId}
                options={enabledAgents.map((a) => ({
                  value: a.agentId,
                  label: a.displayName || a.name || a.agentId,
                }))}
              />
            </div>
          )}
        </div>

        {/* ── 第二步：任务目标与验收标准 ── */}
        <div className={styles.sectionCardSurface}>
          <div className={styles.sectionHeader}>
            <span className={styles.sectionTitle}>2. 任务目标与上下文</span>
            <Select
              size="small"
              value={priority}
              style={{ width: 92 }}
              onChange={(val) => setPriority(val as TaskPriorityWire)}
              options={[
                { value: 'p0', label: 'P0 紧急' },
                { value: 'p1', label: 'P1 高' },
                { value: 'p2', label: 'P2 中' },
                { value: 'p3', label: 'P3 低' },
              ]}
            />
          </div>

          <Space direction="vertical" size={10} style={{ width: '100%' }}>
            <Input
              placeholder="简明描述任务目标（必填）"
              value={title}
              onChange={(e) => setTitle(e.target.value)}
              data-testid="workflow-launch-title"
            />
            <div>
              <div
                style={{
                  display: 'flex',
                  justifyContent: 'space-between',
                  marginBottom: 4,
                }}
              >
                <Text type="secondary" style={{ fontSize: 12 }}>
                  {mobile ? '背景描述' : '背景描述（支持 Markdown，将作为首节点输入上下文）'}
                </Text>
                <Segmented
                  size="small"
                  value={descTab}
                  onChange={(v) => setDescTab(v as 'edit' | 'preview')}
                  options={[
                    { label: '编辑', value: 'edit' },
                    { label: '预览', value: 'preview' },
                  ]}
                />
              </div>
              {descTab === 'edit' ? (
                <TextArea
                  rows={4}
                  value={description}
                  onChange={(e) => setDescription(e.target.value)}
                  placeholder="背景、复现路径、涉及模块或关键约束…"
                />
              ) : (
                <div
                  style={{
                    minHeight: 96,
                    padding: 10,
                    borderRadius: 8,
                    border: '1px solid var(--pudding-chat-border)',
                    background: 'var(--pudding-chat-bg)',
                  }}
                >
                  <TaskMarkdown content={description} emptyText="暂无内容" />
                </div>
              )}
            </div>
            <TextArea
              rows={2}
              value={acceptanceCriteria}
              onChange={(e) => setAcceptanceCriteria(e.target.value)}
              placeholder="验收标准（将自动传递给 Checker 完成门禁作为验收依据）"
            />
          </Space>
        </div>

        {/* ── 第三步：模型路由（启动时显式指定或覆盖模板默认） ── */}
        {startImmediately && (
          <div className={styles.sectionCardSurface}>
            <div className={styles.sectionHeader}>
              <span className={styles.sectionTitle}>
                3. 模型路由配置（可覆盖模板默认）
              </span>
              {activeDef?.document?.defaultNodeRouteKey && (
                <Tag color="geekblue" style={{ marginInlineEnd: 0 }}>
                  模板默认：{formatRouteDisplayLabel(activeDef.document.defaultNodeRouteKey)}
                </Tag>
              )}
            </div>
            <Space direction="vertical" size={8} style={{ width: '100%' }}>
              <div>
                <Text type="secondary" style={{ fontSize: 12 }}>
                  执行节点默认模型（未在节点属性单独指定时生效）
                </Text>
                <Select
                  allowClear
                  showSearch
                  optionFilterProp="label"
                  loading={loadingLlmRoutes}
                  style={{ width: '100%', marginTop: 4 }}
                  placeholder="请选择模型（或选择「继承工作区默认主智能体模型」）"
                  value={defaultNodeRouteKey}
                  onChange={(val) => setDefaultNodeRouteKey(val || undefined)}
                  options={llmRouteOptions}
                  data-testid="workflow-launch-node-route"
                />
              </div>
              <div>
                <Text type="secondary" style={{ fontSize: 12 }}>
                  检查器 / 判定模型（L2 Checker，留空则与执行节点模型一致）
                </Text>
                <Select
                  allowClear
                  showSearch
                  optionFilterProp="label"
                  loading={loadingLlmRoutes}
                  style={{ width: '100%', marginTop: 4 }}
                  placeholder="留空复用上方执行模型，或单独指定轻量判定模型"
                  value={defaultCheckerRouteKey}
                  onChange={(val) =>
                    setDefaultCheckerRouteKey(val || undefined)
                  }
                  options={llmRouteOptions}
                  data-testid="workflow-launch-checker-route"
                />
              </div>
            </Space>
          </div>
        )}

        {/* ── 第四步：启动策略 ── */}
        <div className={styles.sectionCard}>
          <div className={styles.sectionHeader}>
            <span className={styles.sectionTitle}>
              <ThunderboltOutlined /> 4. 启动时机
            </span>
          </div>
          <Radio.Group
            value={startImmediately ? 'now' : 'draft'}
            onChange={(e) => setStartImmediately(e.target.value === 'now')}
          >
            <Space direction="vertical">
              <Radio value="now">
                立即发起 Workflow Run（自动派生首节点子智能体或进入启动审批）
              </Radio>
              <Radio value="draft">仅登记到任务账本（稍后手动或由事件触发）</Radio>
            </Space>
          </Radio.Group>
        </div>
      </div>
    </Drawer>
  );
};
