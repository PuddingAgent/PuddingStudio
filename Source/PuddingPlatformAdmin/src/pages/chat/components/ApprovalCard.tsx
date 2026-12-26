import { DownOutlined } from '@ant-design/icons';
import { plainText, systemLabel } from '@/taskPresentation';
import { approvalSummary } from '@/taskPresentation/approval';
import { isAlreadyResolvedConflict } from '@/services/mobileApi';
import type { ApprovalLeaseScope } from '@/services/platform/api';
// ── ApprovalCard：工具审批卡片（P0#1 + 临时放行租约 / 建议加入自动规则）──
import { Button, Checkbox, Dropdown, Input, Space, Tag, Typography } from 'antd';
import React, { useMemo, useState } from 'react';
import type { ApprovalCardData } from '../client/types';
import { RISK_COLORS, useApprovalStyles } from '../styles/approval.styles';

export type ApprovalDecision = NonNullable<ApprovalCardData['decision']>;

export interface ApprovalDecisionExtra {
  leaseMinutes?: 15 | 30 | 60;
  leaseScope?: ApprovalLeaseScope;
  suggestAutoRule?: boolean;
  comment?: string;
  idempotencyKey?: string;
}

interface ApprovalCardProps {
  approvalId: string;
  onceOnly?: boolean;
  leaseAllowed?: boolean;
  taskId?: string;
  toolName: string;
  description: string;
  riskLevel: ApprovalCardData['riskLevel'];
  arguments?: Record<string, unknown>;
  status: ApprovalCardData['status'];
  decision?: ApprovalCardData['decision'];
  reason?: string;
  requestedAt?: string;
  expiresAt?: string;
  readOnly?: boolean;
  /** 决策回调：由父组件负责调用 POST /api/sessions/{sessionId}/decide。 */
  onDecide?: (
    decision: ApprovalDecision,
    reason?: string,
    extra?: ApprovalDecisionExtra,
  ) => void | Promise<void>;
}

// 风险标签文案；颜色/背景集中在 approval.styles.ts 顶部 RISK_COLORS（语义=严重度，非状态色阶）
const RISK_META: Record<
  ApprovalCardData['riskLevel'],
  { label: string; color: string; background: string }
> = {
  low: { label: '低风险', ...RISK_COLORS.low },
  medium: { label: '中风险', ...RISK_COLORS.medium },
  high: { label: '高风险', ...RISK_COLORS.high },
  critical: { label: '严重风险', ...RISK_COLORS.critical },
};

const DECISION_LABEL: Record<ApprovalDecision, string> = {
  allow_once: '允许一次',
  approve: '已允许',
  approve_lease: '临时放行',
  always_allow: '始终允许',
  deny: '拒绝',
  reject: '拒绝',
};

const STATUS_LABEL: Record<ApprovalCardData['status'], string> = {
  pending: '待审批',
  approved: '已批准',
  denied: '已拒绝',
};

const ApprovalCard: React.FC<ApprovalCardProps> = ({
  approvalId,
  onceOnly,
  leaseAllowed = !onceOnly,
  taskId,
  toolName,
  description,
  riskLevel,
  arguments: rawArguments,
  status,
  decision,
  reason,
  expiresAt,
  onDecide,
  readOnly,
}) => {
  const { styles } = useApprovalStyles();
  const [pendingReason, setPendingReason] = useState('');
  const [suggestAutoRule, setSuggestAutoRule] = useState(false);
  const [submitting, setSubmitting] = useState<string | null>(null);
  const [failed, setFailed] = useState(false);
  const [alreadyResolvedBy, setAlreadyResolvedBy] = useState<string | null>(null);

  const risk = RISK_META[riskLevel] ?? RISK_META.medium;
  const isExpired = useMemo(() => {
    if (status !== 'pending' || !expiresAt) return false;
    const parsed = Date.parse(expiresAt);
    return Number.isFinite(parsed) && Date.now() > parsed;
  }, [status, expiresAt]);

  const summary = useMemo(
    () => approvalSummary(toolName, description, rawArguments),
    [toolName, description, rawArguments],
  );
  const requestText = useMemo(() => {
    try {
      return JSON.stringify({ toolName, description, arguments: rawArguments }, null, 2);
    } catch {
      return '无法显示完整请求，请拒绝并要求重新提交。';
    }
  }, [toolName, description, rawArguments]);

  const handleDecide = async (
    nextDecision: ApprovalDecision,
    lease?: { leaseMinutes?: 15 | 30 | 60; leaseScope: ApprovalLeaseScope },
  ) => {
    if (readOnly || !onDecide || submitting) return;
    setSubmitting(lease ? `lease_${lease.leaseMinutes ?? lease.leaseScope}` : nextDecision);
    setFailed(false);
    setAlreadyResolvedBy(null);
    const trimmedReason = pendingReason.trim() || undefined;
    const isDeny = nextDecision === 'deny' || nextDecision === 'reject';
    const hasExtra =
      Boolean(lease) || (!isDeny && suggestAutoRule);

    try {
      if (hasExtra) {
        await onDecide(nextDecision, trimmedReason, {
          ...(lease ? { leaseScope: lease.leaseScope } : {}),
          ...(lease?.leaseMinutes ? { leaseMinutes: lease.leaseMinutes } : {}),
          ...(!isDeny && suggestAutoRule ? { suggestAutoRule: true } : {}),
          ...(trimmedReason ? { comment: trimmedReason } : {}),
          idempotencyKey: `web_apr_${approvalId}_${Date.now().toString(36)}`,
        });
      } else {
        await onDecide(nextDecision, trimmedReason);
      }
    } catch (error) {
      const conflict = isAlreadyResolvedConflict(error);
      if (conflict.resolved) {
        setAlreadyResolvedBy(conflict.resolvedByClient || '其他客户端');
      } else {
        setFailed(true);
      }
    } finally {
      setSubmitting(null);
    }
  };

  const isPending = status === 'pending' && !isExpired && !alreadyResolvedBy;
  const isResolved = status === 'approved' || status === 'denied';

  const leaseMenuItems = [
    {
      key: '15m',
      label: '允许 15 分钟（同工具与工作区）',
      onClick: () =>
        void handleDecide('approve_lease', {
          leaseMinutes: 15,
          leaseScope: 'agent_workspace_tool',
        }),
    },
    {
      key: '30m',
      label: '允许 30 分钟（同工具与工作区）',
      onClick: () =>
        void handleDecide('approve_lease', {
          leaseMinutes: 30,
          leaseScope: 'agent_workspace_tool',
        }),
    },
    {
      key: '60m',
      label: '允许 60 分钟（同工具与工作区）',
      onClick: () =>
        void handleDecide('approve_lease', {
          leaseMinutes: 60,
          leaseScope: 'agent_workspace_tool',
        }),
    },
    {
      key: 'current_task',
      label: '本任务期间均允许',
      onClick: () =>
        void handleDecide('approve_lease', {
          leaseScope: 'current_task',
        }),
    },
  ].filter((item) => item.key !== 'current_task' || taskId);

  return (
    <div
      className={`approval-card ${styles.cardContainer}`}
      data-testid="approval-card"
      data-approval-id={approvalId}
      data-status={status}
      data-risk={riskLevel}
      style={{ borderLeft: `3px solid ${risk.color}` }}
    >
      <div className={styles.header} data-testid="approval-card-header">
        <span className={styles.title} data-testid="approval-card-tool">
          🔧 {systemLabel(toolName, '工具调用')}
        </span>
        <Tag
          className={styles.tag}
          style={{
            color: 'var(--pudding-chat-text)',
            background: 'transparent',
            borderColor: risk.color,
          }}
          data-testid="approval-card-risk"
        >
          {risk.label}
        </Tag>
        {isResolved && (
          <Tag
            color={status === 'approved' ? 'success' : 'error'}
            className={styles.tag}
            data-testid="approval-card-status"
          >
            {STATUS_LABEL[status]}
          </Tag>
        )}
      </div>

      <dl className={styles.summary}>
        <dt>要做什么</dt>
        <dd data-testid="approval-card-description">{summary.what}</dd>
        <dt>涉及文件或命令</dt>
        <dd>{summary.scope}</dd>
        <dt>能否回滚</dt>
        <dd>{summary.rollback}</dd>
      </dl>
      <details className={styles.request} key={approvalId}>
        <summary>查看原始请求</summary>
        <pre className={styles.argumentsPre} data-testid="approval-card-arguments">
          {requestText}
        </pre>
      </details>

      {isExpired && (
        <Typography.Text
          type="secondary"
          className={styles.metaText}
          data-testid="approval-card-expired"
        >
          ⏰ 审批已过期
        </Typography.Text>
      )}

      {alreadyResolvedBy && (
        <Typography.Text
          type="secondary"
          className={styles.metaText}
          data-testid="approval-card-already-resolved"
        >
          ✓ 该审批已在 {alreadyResolvedBy} 处理完毕
        </Typography.Text>
      )}

      {isResolved && (
        <div data-testid="approval-card-decision">
          <Space size={8} wrap>
            <Tag
              color={
                decision === 'deny' || decision === 'reject' || status === 'denied'
                  ? 'error'
                  : 'success'
              }
              className={styles.tag}
              data-testid="approval-card-decision-tag"
            >
              {decision ? DECISION_LABEL[decision] : STATUS_LABEL[status]}
            </Tag>
            {decision === 'always_allow' && (
              <Typography.Text type="secondary" className={styles.metaText}>
                已加入允许清单
              </Typography.Text>
            )}
          </Space>
          {reason && (
            <div
              className={styles.decisionReason}
              data-testid="approval-card-decision-reason"
            >
              理由：{plainText(reason)}
            </div>
          )}
        </div>
      )}

      {isPending && !readOnly && (
        <div data-testid="approval-card-pending">
          {failed && (
            <Typography.Text type="danger" role="alert">
              未能提交选择，请检查连接后再点一次。若已过期，请重新发送消息。
            </Typography.Text>
          )}
          <div className={styles.reasonRow}>
            <Input
              size="small"
              placeholder="可选：填写审批附言（将一并回传给智能体）"
              value={pendingReason}
              onChange={(e) => setPendingReason(e.target.value)}
              maxLength={200}
              allowClear
              data-testid="approval-card-reason-input"
            />
          </div>
          {leaseAllowed && (
            <div style={{ marginTop: 6 }}>
              <Checkbox
                checked={suggestAutoRule}
                onChange={(e) => setSuggestAutoRule(e.target.checked)}
                data-testid="approval-card-suggest-auto-rule"
              >
                <Typography.Text type="secondary" style={{ fontSize: 12 }}>
                  建议加入自动审批规则（减少后续重复打扰）
                </Typography.Text>
              </Checkbox>
            </div>
          )}
          <Space
            size={8}
            wrap
            className={styles.actions}
            data-testid="approval-card-actions"
          >
            {!onceOnly && (
              <Button
                size="small"
                loading={submitting === 'always_allow'}
                disabled={submitting !== null}
                onClick={() => void handleDecide('always_allow')}
                data-testid="approval-card-always-allow"
              >
                始终允许
              </Button>
            )}
            {leaseAllowed && (
              <Dropdown
                trigger={['click']}
                disabled={submitting !== null}
                menu={{ items: leaseMenuItems }}
              >
                <Button
                  size="small"
                  loading={Boolean(submitting?.startsWith('lease_'))}
                  disabled={submitting !== null}
                  data-testid="approval-card-lease-dropdown"
                >
                  临时放行 <DownOutlined />
                </Button>
              </Dropdown>
            )}
            <Button
              size="small"
              danger
              loading={submitting === 'deny'}
              disabled={submitting !== null}
              onClick={() => void handleDecide('deny')}
              data-testid="approval-card-deny"
            >
              拒绝
            </Button>
            <Button
              size="small"
              type="primary"
              loading={submitting === 'allow_once'}
              disabled={submitting !== null}
              onClick={() => void handleDecide('allow_once')}
              data-testid="approval-card-allow-once"
            >
              允许一次
            </Button>
          </Space>
        </div>
      )}
    </div>
  );
};

export default React.memo(ApprovalCard);
