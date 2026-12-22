import { plainText, systemLabel } from '@/taskPresentation';
import {
  BranchesOutlined,
  CheckCircleOutlined,
  CloseCircleOutlined,
  ExclamationCircleOutlined,
  MessageOutlined,
  RobotOutlined,
  RollbackOutlined,
  SafetyCertificateOutlined,
  SendOutlined,
  SwapOutlined,
  ToolOutlined,
} from '@ant-design/icons';
import {
  App,
  Button,
  Checkbox,
  Collapse,
  Drawer,
  Empty,
  Input,
  Modal,
  Segmented,
  Select,
  Space,
  Tabs,
  Tag,
  Typography,
} from 'antd';
import dayjs from 'dayjs';
import React, { useEffect, useState } from 'react';
import { PuddingStatusBadge } from '@/components';
import type { PuddingStatusTone } from '@/components';
import {
  approvePipelineNode,
  editPipelineHandoff,
  escalatePipelineNodeToMainAgent,
  getPipelineRun,
  rejectPipelineNode,
  rollbackPipelineRun,
  sendPipelineNodeMessage,
  subscribePipelineRunStream,
  updatePipelineNodeGate,
} from '@/services/platform/pipelineApi';
import {
  DECISION_LABELS,
  GATE_MODE_LABELS,
  ISOLATION_LABELS,
  NODE_KIND_LABELS,
  NODE_STATUS_LABELS,
  normalizeDecision,
  normalizeGateMode,
  normalizeIsolationMode,
  normalizeNodeStatus,
  normalizeRunStatus,
  type PipelineApprovalGateMode,
  type TaskPipelineHandoffRecord,
  type TaskPipelineNodeRunRecord,
  type TaskPipelineRunRecord,
} from '@/services/platform/pipelineTypes';
import { useTaskBoardStyles } from './styles';
import { TaskMarkdown } from './TaskMarkdown';

const { Text } = Typography;
const { TextArea } = Input;

type ToolTraceStep = {
  step?: number;
  tool?: string;
  success?: boolean;
  durationMs?: number;
  outputLength?: number;
  error?: string | null;
};

function parseToolTrace(
  json?: string | null,
): { runId?: string; steps: ToolTraceStep[] } | null {
  if (!json) return null;
  try {
    const parsed = JSON.parse(json);
    if (parsed && Array.isArray(parsed.steps)) {
      return { runId: parsed.subAgentRunId, steps: parsed.steps };
    }
  } catch {
    // 非结构化内容回退为原始文本展示
  }
  return null;
}

const ToolTraceTimeline: React.FC<{ json: string }> = ({ json }) => {
  const trace = parseToolTrace(json);
  if (!trace) {
    return <details><summary>查看原始操作记录</summary><pre style={{ margin: 0, whiteSpace: 'pre-wrap' }}>{json}</pre></details>;
  }
  return (
    <div style={{ display: 'flex', flexDirection: 'column', gap: 6 }}>
      {trace.runId && (
        <Text type="secondary" style={{ fontSize: 11 }}>
          助手执行记录 {trace.runId}
        </Text>
      )}
      {trace.steps.map((s, i) => (
        <div
          key={`${s.step ?? i}-${s.tool}`}
          style={{
            display: 'flex',
            alignItems: 'center',
            gap: 8,
            fontSize: 12,
            padding: '4px 8px',
            borderRadius: 6,
            border: `1px solid ${s.success === false ? '#ff4d4f' : 'rgba(128,128,128,0.25)'}`,
          }}
        >
          <Text type="secondary">#{s.step ?? i + 1}</Text>
          {s.success === false ? (
            <CloseCircleOutlined style={{ color: '#ff4d4f' }} />
          ) : (
            <CheckCircleOutlined style={{ color: '#52c41a' }} />
          )}
          <Text strong>{systemLabel(s.tool)}</Text>
          <Text type="secondary">{s.durationMs ?? 0}ms</Text>
          <Text type="secondary">输出 {s.outputLength ?? 0} 字符</Text>
          {s.error && (
            <Text type="danger" ellipsis style={{ flex: 1 }}>
              {plainText(s.error)}
            </Text>
          )}
        </div>
      ))}
    </div>
  );
};

function nodeStatusTone(status: string): PuddingStatusTone {
  switch (status) {
    case 'completed':
      return 'success';
    case 'failed':
    case 'cancelled':
      return 'danger';
    case 'running':
    case 'claimed':
    case 'verifying':
    case 'ready':
      return 'accent';
    case 'awaitingHumanInput':
    case 'awaitingStartApproval':
    case 'awaitingHandoffApproval':
    case 'paused':
    case 'deferred':
      return 'warning';
    default:
      return 'neutral';
  }
}

function formatTime(value?: string | null): string {
  if (!value) return '—';
  const d = dayjs(value);
  return d.isValid() ? d.format('MM-DD HH:mm:ss') : value;
}

export interface PipelineNodeMonitorDrawerProps {
  open: boolean;
  workspaceId: string;
  run: TaskPipelineRunRecord | null;
  node: TaskPipelineNodeRunRecord | null;
  handoff: TaskPipelineHandoffRecord | null;
  onClose: () => void;
  onRunUpdated: (run: TaskPipelineRunRecord) => void;
}

/**
 * 单阶段 Agent 输出、行为监控、聊天与干预界面（参考 deepseek-ai/chat-demo 交互模式）：
 * - 顶部阶段状态栏 + 审批策略快捷切换 + 批准/打回/撤回操作；
 * - Tab 1 对话与行为流：全宽 Assistant Markdown + 可折叠深度思考/工具轨迹 + 内联 Checker 分类器裁决条 + 底部实时聊天/插话输入框；
 * - Tab 2 交接包（Handoff Context）：可查看、评论、追加/替换下游交付上下文；
 * - Tab 3 完成门禁（L1/L2）：逐轮展示确定性检查与 Checker 五态裁决证据；
 * - Tab 4 隔离环境与 Diff：Worktree 分支、Commit 与变更文件清单。
 */
export const PipelineNodeMonitorDrawer: React.FC<
  PipelineNodeMonitorDrawerProps
> = ({ open, workspaceId, run, node, handoff, onClose, onRunUpdated }) => {
  const { message } = App.useApp();
  const { styles } = useTaskBoardStyles();

  const [chatInput, setChatInput] = useState('');
  const [resumeOnSend, setResumeOnSend] = useState(true);
  const [sending, setSending] = useState(false);

  const [handoffMode, setHandoffMode] = useState<'append' | 'replace'>('append');
  const [handoffMsg, setHandoffMsg] = useState('');
  const [handoffComment, setHandoffComment] = useState('');
  const [savingHandoff, setSavingHandoff] = useState(false);

  const [rejectOpen, setRejectOpen] = useState(false);
  const [rejectReason, setRejectReason] = useState('');
  const [acting, setActing] = useState(false);

  useEffect(() => {
    if (!open || !node) return;
    setChatInput('');
    setResumeOnSend(true);
    setHandoffMode(
      handoff?.downstreamContextMode === 'replace' ? 'replace' : 'append',
    );
    setHandoffMsg(handoff?.downstreamMessageMarkdown ?? '');
    setHandoffComment('');
  }, [open, node?.nodeId, handoff?.version]);

  // 打开抽屉且流水线未终结时自动订阅后端 SSE 实时更新
  const runIdForStream = run?.runId;
  const runStatusForStream = run ? normalizeRunStatus(run.status) : '';
  useEffect(() => {
    if (!open || !runIdForStream) return;
    if (runStatusForStream === 'completed' || runStatusForStream === 'cancelled') {
      return;
    }
    return subscribePipelineRunStream(workspaceId, runIdForStream, onRunUpdated);
    // eslint-disable-next-line react-hooks/exhaustive-deps
  }, [open, workspaceId, runIdForStream, runStatusForStream]);

  if (!run || !node) {
    return (
      <Drawer title="阶段节点监控" open={open} onClose={onClose} width="min(920px, 94vw)">
        <Empty description="未选择流水线节点" />
      </Drawer>
    );
  }

  const statusKey = normalizeNodeStatus(node.status);
  const gateKey = normalizeGateMode(node.approvalGateMode);
  const isoKey = normalizeIsolationMode(node.effectiveIsolationMode);
  const awaitingApproval =
    statusKey === 'awaitingStartApproval' ||
    statusKey === 'awaitingHandoffApproval';
  const awaitingHuman = statusKey === 'awaitingHumanInput';

  const handleSendMessage = async () => {
    const content = chatInput.trim();
    if (!content) return;
    setSending(true);
    try {
      const updated = await sendPipelineNodeMessage(
        workspaceId,
        run.runId,
        node.nodeId,
        content,
        resumeOnSend,
      );
      onRunUpdated(updated);
      setChatInput('');
      message.success(
        resumeOnSend ? '已发送消息并恢复该阶段推进' : '已记录阶段消息',
      );
    } catch (err) {
      message.error(plainText(err instanceof Error ? err.message : '发送失败'));
    } finally {
      setSending(false);
    }
  };

  const handleGateChange = async (nextMode: PipelineApprovalGateMode) => {
    setActing(true);
    try {
      const updated = await updatePipelineNodeGate(
        workspaceId,
        run.runId,
        node.nodeId,
        nextMode,
      );
      onRunUpdated(updated);
      message.success(`已更新节点审批策略：${GATE_MODE_LABELS[normalizeGateMode(nextMode)]}`);
    } catch (err) {
      message.error(plainText(err instanceof Error ? err.message : '更新审批策略失败'));
    } finally {
      setActing(false);
    }
  };

  const handleApprove = async (withEditedHandoff = false) => {
    setActing(true);
    try {
      const updated = await approvePipelineNode(workspaceId, run.runId, node.nodeId, {
        note: handoffComment.trim() || undefined,
        updatedDownstreamMessage: withEditedHandoff ? handoffMsg : undefined,
      });
      onRunUpdated(updated);
      message.success('已批准并放行');
    } catch (err) {
      message.error(plainText(err instanceof Error ? err.message : '批准失败'));
    } finally {
      setActing(false);
    }
  };

  const handleReject = async () => {
    const reason = rejectReason.trim();
    if (!reason) return;
    setActing(true);
    try {
      const updated = await rejectPipelineNode(
        workspaceId,
        run.runId,
        node.nodeId,
        reason,
      );
      onRunUpdated(updated);
      setRejectOpen(false);
      setRejectReason('');
      message.success('已附意见打回当前节点重做');
    } catch (err) {
      message.error(plainText(err instanceof Error ? err.message : '打回失败'));
    } finally {
      setActing(false);
    }
  };

  const handleRollbackHere = async () => {
    setActing(true);
    try {
      const updated = await rollbackPipelineRun(
        workspaceId,
        run.runId,
        node.nodeId,
        '从节点监控界面手动撤回至本阶段',
      );
      onRunUpdated(updated);
      message.success(`已撤回至节点「${node.title}」`);
    } catch (err) {
      message.error(plainText(err instanceof Error ? err.message : '撤回失败'));
    } finally {
      setActing(false);
    }
  };

  const handleEscalateMainAgent = async () => {
    setActing(true);
    try {
      const updated = await escalatePipelineNodeToMainAgent(
        workspaceId,
        run.runId,
        node.nodeId,
        '从阶段监控台人工升级交由主代理接管处理',
      );
      onRunUpdated(updated);
      message.success('已升级路由交由主代理接管');
    } catch (err) {
      message.error(plainText(err instanceof Error ? err.message : '升级交主代理失败'));
    } finally {
      setActing(false);
    }
  };

  const handleSaveHandoff = async () => {
    if (!handoff) return;
    setSavingHandoff(true);
    try {
      await editPipelineHandoff(workspaceId, run.runId, node.nodeId, {
        expectedVersion: handoff.version,
        downstreamContextMode: handoffMode,
        downstreamMessageMarkdown: handoffMsg,
        comment: handoffComment.trim() || undefined,
      });
      const refreshed = await getPipelineRun(workspaceId, run.runId);
      onRunUpdated(refreshed);
      setHandoffComment('');
      message.success('交接上下文已保存并留痕');
    } catch (err) {
      message.error(plainText(err instanceof Error ? err.message : '保存交接包失败'));
    } finally {
      setSavingHandoff(false);
    }
  };

  return (
    <>
      <Drawer
        title={
          <Space size={8} wrap>
            <span>{node.title}</span>
            <PuddingStatusBadge tone={nodeStatusTone(statusKey)}>
              {NODE_STATUS_LABELS[statusKey] ?? statusKey}
            </PuddingStatusBadge>
            <Tag color={node.kind === 'mainAgent' ? 'purple' : 'geekblue'} style={{ marginInlineEnd: 0 }}>
              {NODE_KIND_LABELS[node.kind] ?? '其他步骤'}
            </Tag>
            <Tag style={{ marginInlineEnd: 0 }}>{node.nodeId}</Tag>
            {node.verificationLoopCount > 0 && (
              <Tag color="blue" style={{ marginInlineEnd: 0 }}>
                验证第 {node.verificationLoopCount} 轮
              </Tag>
            )}
          </Space>
        }
        open={open}
        onClose={onClose}
        width="min(920px, 94vw)"
        extra={
          <Space size={8} wrap>
            <Select
              size="small"
              value={gateKey}
              disabled={acting}
              style={{ width: 126 }}
              onChange={(val) =>
                void handleGateChange(val as PipelineApprovalGateMode)
              }
              options={[
                { value: 'auto', label: '自动放行' },
                { value: 'approveBeforeStart', label: '启动前审批' },
                { value: 'approveBeforeHandoff', label: '交接前审批' },
                { value: 'approveBoth', label: '双重审批' },
              ]}
            />
            {awaitingApproval && (
              <>
                <Button
                  size="small"
                  type="primary"
                  icon={<CheckCircleOutlined />}
                  loading={acting}
                  onClick={() => void handleApprove(false)}
                >
                  批准放行
                </Button>
                <Button
                  size="small"
                  danger
                  icon={<CloseCircleOutlined />}
                  disabled={acting}
                  onClick={() => setRejectOpen(true)}
                >
                  打回重做
                </Button>
              </>
            )}
            {node.kind !== 'mainAgent' && (
              <Button
                size="small"
                icon={<RobotOutlined />}
                loading={acting}
                onClick={() => void handleEscalateMainAgent()}
                data-testid="pipeline-escalate-main-btn"
              >
                交主代理接管
              </Button>
            )}
            <Button
              size="small"
              icon={<RollbackOutlined />}
              loading={acting}
              onClick={() => void handleRollbackHere()}
            >
              撤回至此
            </Button>
          </Space>
        }
      >
        <div className={styles.detailRoot}>
          {/* ── 隔离与派生子代理身份条 ─────────────────────────────────── */}
          <div
            style={{
              display: 'flex',
              flexWrap: 'wrap',
              gap: 8,
              alignItems: 'center',
              fontSize: 12,
              color: 'var(--pudding-chat-text-muted)',
              padding: '8px 12px',
              borderRadius: 8,
              background: 'var(--pudding-chat-bg)',
              border: '1px solid var(--pudding-chat-border)',
            }}
          >
            <span>
              派生子代理会话：<code>{node.subSessionId ?? '未派生'}</code>
            </span>
            <span>·</span>
            <span>
              隔离模式：{ISOLATION_LABELS[isoKey] ?? '待分配'}
            </span>
            {node.gitBranchName && (
              <>
                <span>·</span>
                <span>
                  <BranchesOutlined /> <code>{node.gitBranchName}</code>
                </span>
              </>
            )}
          </div>

          {/* ── 待人工回复 / 审批高亮提示条 ─────────────────────────────── */}
          {awaitingHuman && (
            <div className={styles.detailAlertBox} role="alert">
              <div className={styles.detailAlertContent}>
                <div className={styles.detailAlertTitle}>
                  <ExclamationCircleOutlined /> 检查器已暂停推进：等待人工回复或干预
                </div>
                <div className={styles.detailAlertReason}>
                  {node.lastQuestionForHuman ||
                    node.lastVerificationSummary ||
                    '子代理可能正在向你提问或等待澄清。请在下方对话输入框回复，提交后将自动恢复该阶段。'}
                </div>
              </div>
            </div>
          )}

          <Tabs
            defaultActiveKey="chat"
            items={[
              {
                key: 'chat',
                label: (
                  <span>
                    <MessageOutlined /> 对话与行为监控 ({node.messages.length})
                  </span>
                ),
                children: (
                  <div
                    style={{
                      display: 'flex',
                      flexDirection: 'column',
                      gap: 12,
                    }}
                  >
                    {/* chat-demo 风格简洁消息与行为轨迹流 */}
                    <div
                      data-testid="pipeline-node-chat-stream"
                      style={{
                        display: 'flex',
                        flexDirection: 'column',
                        gap: 12,
                        maxHeight: '50vh',
                        overflowY: 'auto',
                        padding: '12px 14px',
                        borderRadius: 10,
                        background: 'var(--pudding-chat-bg)',
                        border: '1px solid var(--pudding-chat-border)',
                      }}
                    >
                      {node.messages.length === 0 ? (
                        <Empty
                          image={Empty.PRESENTED_IMAGE_SIMPLE}
                          description="该阶段尚无子代理对话与行为记录，你可以直接发消息启动或引导。"
                        />
                      ) : (
                        node.messages.map((msg) => {
                          const isUser =
                            msg.role === 'user' || msg.role === 'steering';
                          const isChecker = msg.role === 'checker';
                          if (isUser) {
                            return (
                              <div
                                key={msg.messageId}
                                style={{
                                  display: 'flex',
                                  flexDirection: 'column',
                                  alignItems: 'flex-end',
                                }}
                              >
                                <div
                                  style={{
                                    maxWidth: '82%',
                                    padding: '8px 14px',
                                    borderRadius: 18,
                                    background: 'var(--pudding-chat-accent-soft)',
                                    color: 'var(--pudding-chat-text)',
                                    fontSize: 13.5,
                                    lineHeight: '21px',
                                  }}
                                >
                                  <div
                                    style={{
                                      fontSize: 11,
                                      color: 'var(--pudding-chat-accent)',
                                      marginBottom: 2,
                                      fontWeight: 600,
                                    }}
                                  >
                                    {msg.role === 'steering'
                                      ? '干预 / Steering'
                                      : msg.authorId || '用户'}{' '}
                                    · {formatTime(msg.createdAtUtc)}
                                  </div>
                                  <TaskMarkdown content={msg.content} compact />
                                </div>
                              </div>
                            );
                          }

                          if (isChecker) {
                            return (
                              <div
                                key={msg.messageId}
                                style={{
                                  padding: '8px 12px',
                                  borderRadius: 8,
                                  borderLeft: '3px solid var(--pudding-chat-accent)',
                                  background: 'var(--pudding-chat-surface)',
                                  border: '1px solid var(--pudding-chat-border)',
                                  fontSize: 12.5,
                                }}
                              >
                                <div
                                  style={{
                                    display: 'flex',
                                    alignItems: 'center',
                                    justifyContent: 'space-between',
                                    marginBottom: 4,
                                    color: 'var(--pudding-chat-text-muted)',
                                    fontSize: 11.5,
                                  }}
                                >
                                  <span>
                                    <SafetyCertificateOutlined /> Checker 完成门禁裁决
                                  </span>
                                  <span>{formatTime(msg.createdAtUtc)}</span>
                                </div>
                                <TaskMarkdown content={msg.content} compact />
                              </div>
                            );
                          }

                          // Assistant / SubAgent 全宽平铺输出（对齐 chat-demo）
                          return (
                            <div
                              key={msg.messageId}
                              style={{
                                padding: '10px 12px',
                                borderRadius: 10,
                                background: 'var(--pudding-chat-surface)',
                                border: '1px solid color-mix(in srgb, var(--pudding-chat-border) 70%, transparent)',
                              }}
                            >
                              <div
                                style={{
                                  display: 'flex',
                                  alignItems: 'center',
                                  justifyContent: 'space-between',
                                  marginBottom: 6,
                                  fontSize: 12,
                                  color: 'var(--pudding-chat-text-muted)',
                                }}
                              >
                                <Text strong style={{ fontSize: 12.5 }}>
                                  阶段子代理 · {node.title}
                                </Text>
                                <span>{formatTime(msg.createdAtUtc)}</span>
                              </div>
                              {msg.reasoning && (
                                <Collapse
                                  size="small"
                                  style={{ marginBottom: 8 }}
                                  items={[
                                    {
                                      key: 'reasoning',
                                      label: '深度思考轨迹',
                                      children: (
                                        <pre className={styles.rawMarkdownPre}>
                                          {msg.reasoning}
                                        </pre>
                                      ),
                                    },
                                  ]}
                                />
                              )}
                              {msg.toolCallsJson && (
                                <Collapse
                                  size="small"
                                  style={{ marginBottom: 8 }}
                                  items={[
                                    {
                                      key: 'tools',
                                      label: (
                                        <span>
                                          <ToolOutlined /> 工具调用行为记录
                                        </span>
                                      ),
                                      children: (
                                        <ToolTraceTimeline json={msg.toolCallsJson} />
                                      ),
                                    },
                                  ]}
                                />
                              )}
                              <TaskMarkdown content={msg.content} />
                            </div>
                          );
                        })
                      )}
                    </div>

                    {/* 底部固定聊天与干预输入区 */}
                    <div
                      style={{
                        padding: 12,
                        borderRadius: 12,
                        border: '1px solid var(--pudding-chat-border)',
                        background: 'var(--pudding-chat-surface)',
                      }}
                    >
                      <TextArea
                        rows={3}
                        value={chatInput}
                        onChange={(e) => setChatInput(e.target.value)}
                        placeholder={
                          awaitingHuman
                            ? '回复该阶段子代理的提问，提交后将自动唤醒继续执行…'
                            : '向该阶段独立子代理发送消息、补充上下文或实时干预…'
                        }
                        onKeyDown={(e) => {
                          if ((e.ctrlKey || e.metaKey) && e.key === 'Enter') {
                            e.preventDefault();
                            void handleSendMessage();
                          }
                        }}
                      />
                      <div
                        style={{
                          display: 'flex',
                          alignItems: 'center',
                          justifyContent: 'space-between',
                          marginTop: 8,
                          gap: 8,
                          flexWrap: 'wrap',
                        }}
                      >
                        <Checkbox
                          checked={resumeOnSend}
                          onChange={(e) => setResumeOnSend(e.target.checked)}
                        >
                          发送后唤醒/恢复该节点推进
                        </Checkbox>
                        <Button
                          type="primary"
                          icon={<SendOutlined />}
                          loading={sending}
                          disabled={!chatInput.trim()}
                          onClick={() => void handleSendMessage()}
                          data-testid="pipeline-node-send-btn"
                        >
                          发送给阶段子代理
                        </Button>
                      </div>
                    </div>
                  </div>
                ),
              },
              {
                key: 'handoff',
                label: (
                  <span>
                    <SwapOutlined /> 交接包（Handoff）
                    {handoff ? ` v${handoff.version}` : ''}
                  </span>
                ),
                children: !handoff ? (
                  <Empty description="当前节点尚未通过完成门禁生成交接包" />
                ) : (
                  <div className={styles.detailRoot}>
                    <div className={styles.sectionCardSurface}>
                      <div className={styles.sectionHeader}>
                        <span className={styles.sectionTitle}>
                          本节点交付摘要（状态：{handoff.status} · v{handoff.version}）
                        </span>
                        <Tag color={handoff.l1Passed ? 'green' : 'orange'}>
                          L1 {handoff.l1Passed ? '通过' : '未通过'} · 第 {handoff.loopCount} 轮
                        </Tag>
                      </div>
                      <TaskMarkdown content={handoff.summaryMarkdown} />
                    </div>

                    <div className={styles.sectionCard}>
                      <div className={styles.sectionHeader}>
                        <span className={styles.sectionTitle}>
                          传递给下游节点的上下文 / Message
                        </span>
                        <Segmented
                          size="small"
                          value={handoffMode}
                          onChange={(val) =>
                            setHandoffMode(val as 'append' | 'replace')
                          }
                          options={[
                            { label: '追加 (Append)', value: 'append' },
                            { label: '覆盖 (Replace)', value: 'replace' },
                          ]}
                        />
                      </div>
                      <Space direction="vertical" style={{ width: '100%' }} size={8}>
                        <TextArea
                          rows={4}
                          value={handoffMsg}
                          onChange={(e) => setHandoffMsg(e.target.value)}
                          placeholder="输入需要携带给下一个节点的上下文、验收重点或交接说明（支持 Markdown）…"
                        />
                        <Input
                          value={handoffComment}
                          onChange={(e) => setHandoffComment(e.target.value)}
                          placeholder="本次修改备注 / 评论（可选，将记录在修订历史中）"
                        />
                        <Space>
                          <Button
                            loading={savingHandoff}
                            onClick={() => void handleSaveHandoff()}
                            data-testid="pipeline-handoff-save-btn"
                          >
                            保存交接上下文
                          </Button>
                          {statusKey === 'awaitingHandoffApproval' && (
                            <Button
                              type="primary"
                              loading={acting}
                              onClick={() => void handleApprove(true)}
                            >
                              保存并批准交付下游
                            </Button>
                          )}
                        </Space>
                      </Space>
                    </div>

                    {handoff.revisions.length > 0 && (
                      <div className={styles.sectionCard}>
                        <div className={styles.sectionHeader}>
                          <span className={styles.sectionTitle}>
                            交接包修订与评论追溯（{handoff.revisions.length}）
                          </span>
                        </div>
                        {handoff.revisions.map((rev) => (
                          <div key={rev.version} className={styles.commentItem}>
                            <div className={styles.commentHeader}>
                              <Space size={6}>
                                <Tag>v{rev.version}</Tag>
                                <Text strong style={{ fontSize: 12 }}>
                                  {rev.editedBy}
                                </Text>
                                <Tag color="blue">{rev.downstreamContextMode}</Tag>
                              </Space>
                              <Text type="secondary" style={{ fontSize: 11.5 }}>
                                {formatTime(rev.createdAtUtc)}
                              </Text>
                            </div>
                            {rev.comment && (
                              <Text
                                type="secondary"
                                style={{ display: 'block', fontSize: 12, marginBottom: 4 }}
                              >
                                备注：{rev.comment}
                              </Text>
                            )}
                            <TaskMarkdown content={rev.messageMarkdown} compact />
                          </div>
                        ))}
                      </div>
                    )}
                  </div>
                ),
              },
              {
                key: 'verification',
                label: (
                  <span>
                    <SafetyCertificateOutlined /> 完成门禁报告 (
                    {node.verifications.length})
                  </span>
                ),
                children:
                  node.verifications.length === 0 ? (
                    <Empty description="尚未产生 L1 / L2 验证记录" />
                  ) : (
                    <div className={styles.detailRoot}>
                      {node.verifications.map((ver) => {
                        const dec = normalizeDecision(ver.finalDecision);
                        return (
                          <div
                            key={ver.verificationId}
                            className={styles.sectionCardSurface}
                          >
                            <div className={styles.sectionHeader}>
                              <Space size={8}>
                                <Text strong>第 {ver.loopIndex} 轮校验</Text>
                                <Tag
                                  color={
                                    dec === 'handoff'
                                      ? 'green'
                                      : dec === 'continue'
                                        ? 'blue'
                                        : dec === 'needHuman'
                                          ? 'orange'
                                          : 'red'
                                  }
                                >
                                  {DECISION_LABELS[dec] ?? dec}
                                </Tag>
                                <Tag>{plainText(ver.reasonCode)}</Tag>
                                {ver.wasDowngraded && (
                                  <Tag color="volcano">门禁降级</Tag>
                                )}
                              </Space>
                              <Text type="secondary" style={{ fontSize: 11.5 }}>
                                {formatTime(ver.createdAtUtc)}
                              </Text>
                            </div>
                            <div style={{ marginBottom: 8, fontSize: 13 }}>
                              {ver.summary}
                            </div>
                            {ver.l1Results.length > 0 && (
                              <div
                                style={{
                                  display: 'flex',
                                  flexDirection: 'column',
                                  gap: 4,
                                  marginBottom: 8,
                                }}
                              >
                                {ver.l1Results.map((l1) => (
                                  <div
                                    key={l1.checkId}
                                    style={{
                                      fontSize: 12,
                                      padding: '4px 8px',
                                      borderRadius: 6,
                                      background: 'var(--pudding-chat-bg)',
                                    }}
                                  >
                                    <Tag
                                      color={l1.passed ? 'green' : 'red'}
                                      style={{ marginInlineEnd: 6 }}
                                    >
                                      {l1.passed ? 'L1 通过' : 'L1 失败'}
                                    </Tag>
                                    <Text strong>{l1.checkId}</Text>：{l1.summary}
                                  </div>
                                ))}
                              </div>
                            )}
                            {ver.feedbackToSubAgent && (
                              <Text
                                type="secondary"
                                style={{ display: 'block', fontSize: 12 }}
                              >
                                回流反馈：{ver.feedbackToSubAgent}
                              </Text>
                            )}
                            {ver.questionForHuman && (
                              <Text
                                type="warning"
                                style={{ display: 'block', fontSize: 12 }}
                              >
                                待人工确认：{ver.questionForHuman}
                              </Text>
                            )}
                          </div>
                        );
                      })}
                    </div>
                  ),
              },
              {
                key: 'isolation',
                label: (
                  <span>
                    <BranchesOutlined /> 隔离环境与变更
                  </span>
                ),
                children: (
                  <div className={styles.sectionCard}>
                    <div className={styles.metaGrid}>
                      <div className={styles.metaCell}>
                        <span className={styles.metaLabel}>生效隔离模式</span>
                        <span className={styles.metaValue}>
                          {ISOLATION_LABELS[isoKey] ?? '尚未分配'}
                        </span>
                      </div>
                      <div className={styles.metaCell}>
                        <span className={styles.metaLabel}>租约 ID</span>
                        <span className={styles.metaValue}>
                          {node.leaseId ?? '—'}
                        </span>
                      </div>
                      <div className={styles.metaCell}>
                        <span className={styles.metaLabel}>Git 分支</span>
                        <span className={styles.metaValue}>
                          {node.gitBranchName ?? '—'}
                        </span>
                      </div>
                      <div className={styles.metaCell}>
                        <span className={styles.metaLabel}>
                          Base → Head Commit
                        </span>
                        <span className={styles.metaValue}>
                          {node.baseCommitSha
                            ? `${node.baseCommitSha.slice(0, 8)} → ${(node.headCommitSha ?? node.baseCommitSha).slice(0, 8)}`
                            : '—'}
                        </span>
                      </div>
                      <div
                        className={`${styles.metaCell} ${styles.metaCellFull}`}
                      >
                        <span className={styles.metaLabel}>隔离工作目录</span>
                        <span className={styles.metaValue}>
                          <code>{node.workingDirectoryPath ?? '—'}</code>
                        </span>
                      </div>
                    </div>
                    {handoff && (
                      <div style={{ marginTop: 12 }}>
                        <Text strong style={{ fontSize: 12.5 }}>
                          变更文件（{handoff.changedFiles.length}）
                        </Text>
                        <div style={{ marginTop: 6, marginBottom: 8 }}>
                          {handoff.changedFiles.length === 0 ? (
                            <Text type="secondary" style={{ fontSize: 12 }}>
                              无文件变更
                            </Text>
                          ) : (
                            handoff.changedFiles.map((f) => (
                              <Tag key={f} style={{ marginBottom: 4 }}>
                                {f}
                              </Tag>
                            ))
                          )}
                        </div>
                        {handoff.diffSummary && (
                          <pre className={styles.rawMarkdownPre}>
                            {handoff.diffSummary}
                          </pre>
                        )}
                      </div>
                    )}
                  </div>
                ),
              },
            ]}
          />
        </div>
      </Drawer>

      <Modal
        title={`打回节点「${node.title}」重做`}
        open={rejectOpen}
        onCancel={() => setRejectOpen(false)}
        onOk={() => void handleReject()}
        okText="确认打回"
        okButtonProps={{ danger: true, disabled: !rejectReason.trim() }}
        confirmLoading={acting}
      >
        <TextArea
          rows={3}
          value={rejectReason}
          onChange={(e) => setRejectReason(e.target.value)}
          placeholder="填写打回原因与修改要求，该意见将直接作为 Steering 反馈给本阶段子代理…"
        />
      </Modal>
    </>
  );
};

export default PipelineNodeMonitorDrawer;
