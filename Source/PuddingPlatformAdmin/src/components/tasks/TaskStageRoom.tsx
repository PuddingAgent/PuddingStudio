import React, { useCallback, useEffect, useState } from 'react';
import {
  Alert,
  App,
  Button,
  Card,
  Form,
  Input,
  Modal,
  Popconfirm,
  Select,
  Space,
  Switch,
  Tag,
  Typography,
  theme,
} from 'antd';
import {
  cancelTask,
  closeTask,
  type WorkspaceAgentDto,
} from '@/services/platform/api';
import {
  stageError,
  stageEvents,
  type StageKey,
  type TaskRoomDto,
  type TaskStageDto,
  type StageUpdate,
} from '@/services/taskStageV2Api';
import type { TaskDto } from '@/pages/workspace-tasks/types';
import { watchTasks } from '@/services/platform/taskWatch';
import {
  agentOptions,
  flashHint,
  grid,
  implementPoolHint,
  readOnlyHint,
  stageKeys,
  stageNames,
  statuses,
  usePolicies,
  useSnapshot,
} from './stageShared';
import {
  STAGE_ACQUISITION_OPTIONS,
  formatAcquisitionMode,
  formatFailoverReason,
  formatModelParametersSummary,
  formatModelRef,
} from '@/components/model-pools/modelPoolMeta';
import {
  capabilityName,
  needsWriteScope,
  stageHistory,
  stagePoolOptions,
} from './stagePolicy';
import { StageChecklist } from './StageChecklist';
import type { InboxReview } from './useTaskInbox';

type Props = {
  workspace: string;
  task: TaskDto;
  agents: WorkspaceAgentDto[];
  readOnly?: boolean;
  revision?: number;
  watch?: boolean;
  review?: InboxReview;
  onRefreshReview?: () => void;
  onChanged: (task: TaskDto) => void;
};
type Catalog = ReturnType<typeof usePolicies>;
type Run = (operation: () => Promise<unknown>) => Promise<boolean>;

function stageLabel(s: TaskStageDto) {
  if (
    (s.status === 'passed' || s.status === 'waiting_human') &&
    ['research', 'plan'].includes(s.stageKey)
  )
    return stageNames[s.stageKey] + '完成 ✅';
  if (s.stageKey === 'approve' && s.status === 'ready') return '等待审批';
  if (s.status === 'rejected') return '已打回 R' + s.round;
  if (s.stageKey === 'verify' && ['running', 'verifying'].includes(s.status))
    return '测试验收中';
  return statuses[s.status];
}

function HumanDecision({
  room,
  current,
  api,
  disabled,
  incomplete,
  run,
}: {
  room: TaskRoomDto;
  current: TaskStageDto;
  api: Catalog['api'];
  disabled: boolean;
  incomplete: boolean;
  run: Run;
}) {
  const { token } = theme.useToken();
  const [target, setTarget] = useState<StageKey>();
  const [reason, setReason] = useState('');
  const [closing, close] = useState(false);
  const [paths, setPaths] = useState('');
  const needScope = needsWriteScope(room, current);
  const writeScopes = paths
    .split(/\r?\n/)
    .map((path) => path.trim())
    .filter(Boolean);
  const { taskId, version: expectedTaskVersion, workspaceId } = room.task;
  // Rejecting verification or final approval sends the work back to implementation.
  // Offer explicit earlier stages there, so the dialog always names the actual destination.
  const redo = ['research', 'plan', 'implement'].includes(current.stageKey);
  const targets = stageKeys
    .slice(0, stageKeys.indexOf(current.stageKey) + (redo ? 1 : 0))
    .reverse()
    .filter((key) =>
      room.stages.some(
        (s) =>
          s.stageKey === key && s.status !== 'skipped' && s.enabled !== false,
      ),
    );
  const back = async () => {
    if (!target || !targets.includes(target) || !reason.trim() || disabled)
      return;
    if (
      await run(() =>
        target === current.stageKey
          ? api.decide(taskId, current.stageId, {
              decision: 'rejected',
              reason: reason.trim(),
              deliveryId: current.deliveryId ?? undefined,
              expectedTaskVersion,
              expectedVersion: current.version,
            })
          : api.rollback(taskId, current.stageId, {
              targetStageKey: target,
              reason: reason.trim(),
              expectedTaskVersion,
              expectedVersion: current.version,
            }),
      )
    )
      setTarget(undefined);
  };
  return (
    <div
      style={{
        position: 'sticky',
        top: 0,
        zIndex: 3,
        background: token.colorBgContainer,
        paddingBlock: 8,
      }}
    >
      {needScope && (
        <Alert
          showIcon
          type="warning"
          style={{ marginBottom: 8 }}
          message={waitReasons.write_scope_required}
          description={
            <Space direction="vertical" style={{ width: '100%' }}>
              <Input.TextArea
                value={paths}
                disabled={disabled}
                aria-label="允许修改的范围"
                placeholder="每行一个项目内的相对路径，例如 src/tasks"
                onChange={(e) => setPaths(e.target.value)}
              />
              <Button
                type="primary"
                disabled={disabled || !writeScopes.length}
                onClick={() =>
                  run(() =>
                    api.patchTask(taskId, {
                      expectedVersion: expectedTaskVersion,
                      writeScopes,
                    }),
                  )
                }
              >
                保存范围，继续审阅
              </Button>
            </Space>
          }
        />
      )}
      <Space wrap size="small">
        <strong>{stageNames[current.stageKey]} · 等待审批</strong>
        {!needScope && (
          <Button
            type="primary"
            disabled={disabled || incomplete}
            onClick={() =>
              run(() =>
                api.decide(taskId, current.stageId, {
                  decision: 'passed',
                  deliveryId: current.deliveryId ?? undefined,
                  expectedTaskVersion,
                  expectedVersion: current.version,
                }),
              )
            }
          >
            ✓ 同意，进入下一步
          </Button>
        )}
        <Button
          disabled={disabled || !targets.length}
          onClick={() => {
            setReason('');
            setTarget(
              !redo && targets.includes('implement') ? 'implement' : targets[0],
            );
          }}
        >
          ↺ 否决 / 打回
        </Button>
        <Popconfirm
          title="确定取消任务？"
          description="后续阶段将不再推进。"
          okText="确定"
          cancelText="返回"
          onConfirm={() =>
            run(() =>
              cancelTask(workspaceId, taskId, {
                expectedVersion: expectedTaskVersion,
              }),
            )
          }
        >
          <Button danger disabled={disabled}>
            取消任务
          </Button>
        </Popconfirm>
        <Button
          danger
          disabled={disabled}
          onClick={() => {
            setReason('');
            close(true);
          }}
        >
          关闭任务
        </Button>
      </Space>
      {closing && (
        <Modal
          open
          title="关闭任务"
          okText="确认关闭"
          cancelText="取消"
          onCancel={() => close(false)}
          okButtonProps={{ disabled: disabled || !reason.trim() }}
          onOk={async () => {
            if (
              reason.trim() &&
              (await run(() =>
                closeTask(workspaceId, taskId, {
                  expectedVersion: expectedTaskVersion,
                  reason: reason.trim(),
                }),
              ))
            )
              close(false);
          }}
        >
          <Input.TextArea
            rows={3}
            aria-label="关闭原因"
            maxLength={500}
            value={reason}
            onChange={(e) => setReason(e.target.value)}
            placeholder="请填写关闭原因"
          />
        </Modal>
      )}
      {target && (
        <Modal
          open
          title="否决并打回"
          onCancel={() => setTarget(undefined)}
          onOk={back}
          okText="确认打回"
          cancelText="取消"
          okButtonProps={{ disabled: disabled || !reason.trim() }}
        >
          <Space direction="vertical" style={{ width: '100%' }}>
            <Select
              style={{ width: '100%' }}
              aria-label="打回至"
              value={target}
              onChange={setTarget}
              options={targets.map((value) => ({
                value,
                label:
                  value === current.stageKey
                    ? '重做本阶段（' + stageNames[value] + '）'
                    : '打回至' + stageNames[value],
              }))}
            />
            <Input.TextArea
              rows={4}
              aria-label="打回原因"
              value={reason}
              onChange={(e) => setReason(e.target.value)}
              placeholder="必填，请说明需要修改的内容"
            />
          </Space>
        </Modal>
      )}
    </div>
  );
}

function hasDeliveryRecord(stage: TaskStageDto) {
  const d = stage.delivery;
  return !!d && [
    d.summary, d.evidence, d.branch, d.headCommit, d.changedFilesSummary,
    ...(d.executedChecks ?? []),
  ].some((text) => text?.trim());
}

function DeliveryEvidence({ stage }: { stage: TaskStageDto }) {
  const delivery = stage.delivery;
  if (!delivery || !hasDeliveryRecord(stage)) return null;
  const {
    branch,
    headCommit,
    changedFilesSummary,
    executedChecks,
    summary,
    evidence,
  } = delivery;
  return (
    <details open={stage.status === 'waiting_human'} style={{ overflowWrap: 'anywhere', whiteSpace: 'pre-wrap' }}>
      <summary style={{ cursor: 'pointer' }}>
        {stageNames[stage.stageKey]}交付记录 · 第 {stage.round} 轮
      </summary>
      {summary && <div>{summary}</div>}
      {branch && (
        <div>
          分支 · <code>{branch}</code>
        </div>
      )}
      {headCommit && (
        <div>
          提交 · <code>{headCommit}</code>
        </div>
      )}
      {changedFilesSummary && <div>改动范围 · {changedFilesSummary}</div>}
      {evidence && <div>{evidence}</div>}
      {!!executedChecks?.length && (
        <ul>
          {executedChecks.map((check, i) => (
            <li key={i}>{check}</li>
          ))}
        </ul>
      )}
    </details>
  );
}

const waitReasons: Record<string, string> = {
  stage_limit: '已达到该阶段的并发上限，空出名额后会继续。',
  waiting_for_matching_tier_agent:
    '暂时没有可用的强模型或验收工具（CLI），正在等待符合要求的智能体空闲。',
  waiting_for_matching_pool: '暂时没有符合要求的模型，请检查所选模型池。',
  write_scope_required: '实施前，请先填写允许修改的文件或目录',
  write_scope_conflict: '其他任务正在修改同一范围，请核对计划修改的文件。',
  waiting_dependency: '正在等待前置任务完成。',
  dependency_broken: '前置任务未能完成，请检查依赖关系。',
  'stage.agent_busy': '智能体正在忙，空闲后会继续。',
  'stage.timeout': '阶段执行超时，请检查阶段设置后重试。',
  'stage.execution_failed': '阶段执行失败，请检查阶段设置后重试。',
  'stage.model_unavailable': '所选模型已不可用，请检查模型池或更换模型。',
  'stage.operator_unavailable': '执行账号无法修改此工作区，请联系工作区管理员。',
  'stage.project_unavailable': '无法打开项目，请检查项目目录和当前分支。',
  'stage.reclaim_failed': '未能释放任务智能体，请检查智能体的运行状态。',
  'stage.worktree_changed': '工作目录已有变动，请核对修改后再重试。',
  'stage.write_scope_conflict': '文件修改受限，请核对允许修改的范围和实际改动。',
  rate_limited: '模型请求过于频繁，请稍后重试或更换模型池。',
  insufficient_balance: '模型服务余额不足，请充值或更换模型池。',
  circuit_open: '模型服务暂时不可用，请稍后重试或更换模型池。',
  cli_start_failed: '本机命令行工具启动失败，请检查安装和配置。',
  no_output_timeout: '模型未在规定时间内返回内容，请稍后重试或更换模型池。',
};

function StageDetails({
  room,
  stage,
  agents,
  catalog,
  disabled,
  run,
}: {
  room: TaskRoomDto;
  stage: TaskStageDto;
  agents: WorkspaceAgentDto[];
  catalog: Catalog;
  disabled: boolean;
  run: Run;
}) {
  const { stageId, stageKey, status } = stage;
  const { api } = catalog;
  const id = room.task.taskId;
  const [adjust, setAdjust] = useState(false);
  const step = {
    ...room.policyTemplate?.steps.find((s) => s.stageKey === stageKey),
    ...stage,
  };
  const items = room.checklistsByStageId[stageId] ?? [];
  const history = [
    ...(stage.verdicts ?? []),
    ...stageHistory(room.recentTimeline ?? [], stage),
  ];
  const failovers = (room.recentTimeline ?? []).filter(
    (e) =>
      (e.event === 'stage.model_failover' ||
        e.eventType === 'stage.model_failover') &&
      (e.stageId === stageId ||
        e.stageKey === stageKey ||
        (!e.stageKey && !e.stageId)),
  );
  const name = (agentId?: string | null) => {
    const agent = agents.find((a) => a.agentId === agentId);
    return agent?.displayName || agent?.name || agentId || '未分配';
  };
  const executor =
    stage.executorAgentId || stage.assignedAgentId || stage.agentId;
  const poolIds = stage.poolId ? [stage.poolId] : (step.allowedPoolIds ?? []);
  const capabilities = [...new Set(poolIds.map(capabilityName))];
  const boundPoolSummary = poolIds.length
    ? poolIds.map((pid) => catalog.poolName(pid)).join(' / ')
    : stageKey === 'approve'
      ? '人工确认'
      : stageKey === 'archive'
        ? '系统归档'
        : '未指定模型池';
  const modelParamSummary = formatModelParametersSummary(stage.modelParameters);
  const hasActualModel = Boolean(
    stage.sourceKind || stage.providerId || stage.modelId,
  );
  const canDispatch =
    status === 'ready' && !['approve', 'archive'].includes(stageKey);
  const canAdjust =
    status === 'blocked' ||
    (stageKey !== 'archive' && ['ready', 'pending'].includes(status));
  // 范围提示由审批表单按实际填写情况显示，保存后原因码会保留至审批完成。
  const reason = stage.waitingReason;
  const waiting =
    reason &&
    reason !== 'write_scope_required' &&
    (waitReasons[reason] ?? stageError({ code: reason }));
  const scopeCheck = items.find(
    (item) => item.code === 'verify.no_out_of_scope_diff',
  );
  const warning =
    stage.outOfScopeFiles?.length ||
    (!scopeCheck?.checked && scopeCheck?.evidence);
  const verifier =
    stage.reviewerAgentId || (stageKey === 'verify' ? executor : undefined);
  return (
    <div style={{ marginTop: 10 }}>
      <Space wrap>
        <strong>
          {stageNames[stageKey]} · R{stage.round}
        </strong>
        {stage.poolId ? (
          <Tag color="blue">命中池 · {catalog.poolName(stage.poolId)}</Tag>
        ) : (
          <Tag>{boundPoolSummary}</Tag>
        )}
        {stageKey !== 'approve' && step.agentAcquisitionMode && (
          <Tag color="geekblue">
            {formatAcquisitionMode(step.agentAcquisitionMode)}
          </Tag>
        )}
        {step.requireHumanApproval && <Tag color="orange">人工确认</Tag>}
        {canAdjust && (
          <Button
            size="small"
            disabled={disabled}
            onClick={() => setAdjust(true)}
          >
            调整阶段
          </Button>
        )}
        {canDispatch && (
          <Button
            size="small"
            type="primary"
            disabled={disabled}
            onClick={() =>
              run(() =>
                api.dispatch(id, stageId, { expectedVersion: stage.version }),
              )
            }
          >
            手动派单
          </Button>
        )}
      </Space>
      <div style={{ ...grid, marginBlock: 8 }}>
        {capabilities.length > 0 && (
          <span>模型能力 · {capabilities.join(' / ')}</span>
        )}
        {stageKey !== 'approve' && stageKey !== 'verify' && (
          <span>执行智能体 · {name(executor)}</span>
        )}
        {(stageKey === 'verify' || verifier) && (
          <span>验收智能体 · {name(verifier)}</span>
        )}
        {hasActualModel && (
          <span>
            执行模型 ·{' '}
            {formatModelRef(stage.sourceKind, stage.providerId, stage.modelId)}
          </span>
        )}
        {modelParamSummary && <span>运行参数 · {modelParamSummary}</span>}
      </div>
      {waiting && <Alert type="info" showIcon message={waiting} />}
      {(stage.goal || step.promptTemplate) && (
        <details>
          <summary>阶段目标</summary>
          <div style={{ whiteSpace: 'pre-wrap', overflowWrap: 'anywhere' }}>
            {stage.goal || step.promptTemplate}
          </div>
        </details>
      )}
      <DeliveryEvidence stage={stage} />
      {warning ? (
        <Alert
          showIcon
          type="error"
          message="发现超出计划范围的修改，请核对文件后再验收。"
          description={
            stage.outOfScopeFiles?.join('、') || scopeCheck?.evidence
          }
        />
      ) : null}
      {stage.lastRollbackReason && (
        <Alert
          type="warning"
          message={'已打回 R' + stage.round + ' · ' + stage.lastRollbackReason}
        />
      )}
      {failovers.length > 0 && (
        <Card
          size="small"
          title={`自动切模记录（${failovers.length}）`}
          style={{ marginBlock: 8 }}
        >
          <Space direction="vertical" size={6} style={{ width: '100%' }}>
            {failovers.map((item, idx) => (
              <Space key={idx} wrap size={6}>
                {item.poolId && (
                  <Tag color="blue">{catalog.poolName(item.poolId)}</Tag>
                )}
                <span>
                  {formatModelRef(
                    item.fromSourceKind,
                    item.fromProviderId,
                    item.fromModelId,
                  )}
                </span>
                <Tag color="orange">
                  {formatFailoverReason(item.reasonCode)}
                </Tag>
                <span>→</span>
                <strong>
                  {formatModelRef(
                    item.toSourceKind,
                    item.toProviderId,
                    item.toModelId,
                  )}
                </strong>
                {(item.occurredAtUtc || item.createdAtUtc) && (
                  <Typography.Text type="secondary" style={{ fontSize: 12 }}>
                    {(item.occurredAtUtc || item.createdAtUtc || '')
                      .slice(0, 19)
                      .replace('T', ' ')}
                  </Typography.Text>
                )}
              </Space>
            ))}
          </Space>
        </Card>
      )}
      {history.length > 0 && (
        <details>
          <summary style={{ cursor: 'pointer' }}>
            查看历次打回与验收记录
          </summary>
          {history.map((h, i) => (
            <div key={i}>
              {h.round ? 'R' + h.round + ' · ' : ''}
              {h.stageKey && stageNames[h.stageKey]}
              {h.decision === 'passed' ? '通过' : '打回'}{' '}
              {h.targetStageKey && stageNames[h.targetStageKey]} ·{' '}
              {h.reason || h.summary || h.createdAtUtc}
            </div>
          ))}
        </details>
      )}
      {items.length > 0 ? (
        <StageChecklist
          items={items}
          disabled={disabled || status !== 'running'}
          save={({ itemId, checked, evidence }) =>
            run(() =>
              api.checklist(
                id,
                stageId,
                [{ itemId, checked, evidence }],
                stage.version,
              ),
            )
          }
        />
      ) : (
        <Typography.Text type="secondary">
          {stageKey === 'approve'
            ? '请核对前序阶段的交付记录与检查证据。'
            : stageKey === 'archive'
              ? '系统负责归档，无需手动勾选。'
              : '本阶段暂无检查项，请刷新阶段查看最新清单。'}
        </Typography.Text>
      )}
      {adjust && (
        <Modal
          open
          title={'调整' + stageNames[stageKey]}
          onCancel={() => setAdjust(false)}
          footer={null}
        >
          <Alert type="warning" message={flashHint} />
          <Form<StageUpdate>
            layout="vertical"
            disabled={disabled}
            initialValues={{
              ...step,
              goal: step.goal ?? step.promptTemplate,
              agentAcquisitionMode: step.agentAcquisitionMode ?? 'inherit_pool',
            }}
            onFinish={async (values) => {
              if (
                await run(() =>
                  api.updateStage(id, stageId, {
                    ...values,
                    expectedVersion: stage.version,
                  }),
                )
              )
                setAdjust(false);
            }}
          >
            <Alert
              type="info"
              message="调整阶段会重新生成本阶段的检查清单，请先核对已有证据。"
            />
            <Form.Item label="阶段目标" name="goal">
              <Input.TextArea rows={2} />
            </Form.Item>
            {catalog.pools.feedback}
            <Form.Item
              label="绑定模型池"
              name="allowedPoolIds"
              rules={
                ['approve', 'archive'].includes(stageKey)
                  ? []
                  : [{ required: true, message: '请选择模型池' }]
              }
              extra={stageKey === 'implement' ? implementPoolHint : undefined}
            >
              <Select
                mode="multiple"
                optionFilterProp="label"
                options={stagePoolOptions(catalog.poolOptions, stageKey)}
                placeholder="选择工作区有效模型池"
              />
            </Form.Item>
            <Form.Item label="智能体获取策略" name="agentAcquisitionMode">
              <Select options={STAGE_ACQUISITION_OPTIONS} />
            </Form.Item>
            <Form.Item name="preferredAgentIds" label="偏好智能体">
              <Select
                mode="multiple"
                optionFilterProp="label"
                options={agentOptions(agents)}
              />
            </Form.Item>
            {catalog.packs.feedback}
            <Form.Item name="rulePackIds" label="验收规则包">
              <Select
                mode="multiple"
                optionFilterProp="label"
                options={catalog.packOptions}
              />
            </Form.Item>
            <Form.Item
              name="requireHumanApproval"
              label="需要人工确认"
              valuePropName="checked"
            >
              <Switch
                disabled={
                  disabled || stageKey === 'approve' || stageKey === 'archive'
                }
              />
            </Form.Item>
            <Button type="primary" htmlType="submit">
              保存阶段设置
            </Button>
          </Form>
        </Modal>
      )}
    </div>
  );
}

export function TaskStageRoom({
  workspace,
  task,
  agents,
  readOnly,
  revision,
  watch,
  review,
  onRefreshReview,
  onChanged,
}: Props) {
  const { token } = theme.useToken();
  const { message } = App.useApp();
  const catalog = usePolicies(workspace);
  const { api } = catalog;
  const id = task.taskId;
  const load = useCallback(() => api.room(id), [api, id]);
  const {
    data: room,
    feedback,
    retry,
    error,
  } = useSnapshot(load, task.version + '-' + revision);
  const [chosen, choose] = useState<StageKey>();
  const [templateId, select] = useState<string>();
  const [busy, setBusy] = useState(false);
  const saving = React.useRef(false);
  const [problem, setProblem] = useState('');
  // The standalone workbench supplies its own SSE sequence. Studio detail tabs have no mounted task list.
  useEffect(() => {
    if (!watch) return;
    const controller = new AbortController();
    const key = 'task-room-cursor:' + workspace;
    let timer: number | undefined;
    void watchTasks({
      workspaceId: workspace,
      afterId: localStorage.getItem(key) ?? 0,
      signal: controller.signal,
      onEvent: (event, cursor) => {
        localStorage.setItem(key, cursor);
        if (
          event.taskId === id &&
          stageEvents.some((type) => type === event.eventType) &&
          timer === undefined
        ) {
          timer = window.setTimeout(() => {
            timer = undefined;
            retry();
          }, 250);
        }
      },
    }).catch(() => {
      if (!controller.signal.aborted)
        setProblem('自动更新已暂停，请手动刷新。');
    });
    return () => {
      controller.abort();
      window.clearTimeout(timer);
    };
  }, [watch, id, workspace, retry]);
  if (!room?.task || !room.stages) return feedback;
  const ended = [
    'Closed',
    'Cancelled',
    'Archived',
    'Completed',
    'Failed',
  ].includes(room.task.status);
  const pending =
    room.pendingHumanStage ??
    room.stages.find(
      (s) =>
        s.status === 'waiting_human' ||
        (s.stageKey === 'approve' && s.status === 'ready'),
    );
  // Task details and the room refresh independently. Both must match the clicked request.
  const outdated =
    review?.kind === 'stage' &&
    (review.workspace !== workspace ||
      review.workspace !== room.task.workspaceId ||
      room.task.taskId !== id ||
      review.version !== task.version ||
      review.version !== room.task.version ||
      !pending ||
      pending.stageId !== review.stageId ||
      pending.stageKey !== review.stageKey ||
      pending.version !== review.stageVersion ||
      pending.round !== review.round ||
      (pending.deliveryId ?? null) !== (review.deliveryId ?? null));
  const disabled = !!(readOnly || busy || ended || error || outdated);
  const run: Run = async (operation) => {
    if (disabled || saving.current) return false;
    saving.current = true;
    setBusy(true);
    setProblem('');
    try {
      await operation();
      const updated = await retry();
      if (updated?.task) onChanged(updated.task);
      else setProblem('操作已保存，请刷新查看最新状态。');
      return true;
    } catch (e) {
      const text = stageError(e);
      message.error(text);
      setProblem(text);
      return false;
    } finally {
      saving.current = false;
      setBusy(false);
    }
  };
  const byKey = new Map(room.stages.map((s) => [s.stageKey, s]));
  const current =
    (chosen && byKey.get(chosen)) ||
    pending ||
    room.stages.find(
      (s) => !['pending', 'passed', 'skipped'].includes(s.status),
    ) ||
    room.stages[0];
  const reviewing = pending && !ended && !outdated && current?.stageId === pending.stageId;
  const final = current?.stageKey === 'approve' || current?.stageKey === 'archive';
  const previous = final
    ? room.stages.filter((s) => s.status === 'passed' && stageKeys.indexOf(s.stageKey) < stageKeys.indexOf('approve'))
    : [];
  const incomplete = reviewing && room.checklistsByStageId[current.stageId]?.some(
    (item) => item.required && (!item.checked || !item.evidence?.trim()),
  );
  const missingEvidence = reviewing && ![current, ...previous].some((stage) =>
    hasDeliveryRecord(stage) || room.checklistsByStageId[stage.stageId]?.some((item) => item.evidence?.trim()),
  );
  const selected =
    templateId ??
    room.policyTemplate?.templateId ??
    room.task.dispatchPolicyTemplateId ??
    undefined;
  return (
    <Card
      size="small"
      style={{ minWidth: 0, marginBlock: 8 }}
      aria-label="六阶段项目室"
    >
      {readOnly && <Alert type="info" message={readOnlyHint} />}
      {feedback}
      {problem && (
        <Alert
          type="warning"
          message={problem}
          action={
            <Button
              size="small"
              onClick={() => {
                setProblem('');
                retry();
              }}
            >
              刷新
            </Button>
          }
        />
      )}
      {outdated && (
        <Alert
          type="warning"
          style={{ marginBottom: 8 }}
          message="这条提醒对应的交付已更新，请重新核对。"
          action={<Button onClick={onRefreshReview}>查看最新交付</Button>}
        />
      )}
      {reviewing && pending.stageKey === 'approve' && (
        <Alert type="info" message={byKey.get('archive')?.autoPush
          ? '通过后会进入归档，并按当前设置推送到远端。'
          : '通过后会进入本地归档，不自动推送到远端。'} />
      )}
      {(incomplete || missingEvidence) && (
        <Alert
          type="warning"
          message={incomplete
            ? '必选检查项还没完成或缺少证据，请刷新核对，或打回补充。'
            : '暂未找到交付记录或检查证据，请刷新核对。'}
          action={<Button onClick={retry}>重新加载证据</Button>}
        />
      )}
      {pending && !ended && !outdated && !reviewing && (
        <Button onClick={() => choose(undefined)}>返回待审阶段 · {stageNames[pending.stageKey]}</Button>
      )}
      {reviewing && (
        <HumanDecision
          key={JSON.stringify([pending.stageId, room.task.version, pending.version, pending.round, pending.deliveryId])}
          current={pending}
          room={room}
          api={api}
          incomplete={!!incomplete}
          run={async (action) => {
            const success = await run(action);
            if (success) {
              choose(undefined);
              if (review?.kind === 'stage') onRefreshReview?.();
            }
            return success;
          }}
          disabled={disabled}
        />
      )}
      {room.stages.length > 0 && (
        <nav
          aria-label="阶段进度"
          style={{
            display: 'grid',
            gap: 5,
            gridTemplateColumns: 'repeat(auto-fit,minmax(min(100%,106px),1fr))',
          }}
        >
          {stageKeys.map((key, i) => {
            const s = byKey.get(key);
            const active = current?.stageKey === key;
            return (
              <button
                type="button"
                key={key}
                disabled={!s}
                aria-pressed={active}
                onClick={() => choose(key)}
                style={{
                  textAlign: 'left',
                  cursor: s ? 'pointer' : 'default',
                  padding: '8px 7px',
                  borderRadius: token.borderRadius,
                  border:
                    '1px solid ' +
                    (active ? token.colorPrimary : token.colorBorderSecondary),
                  background: active
                    ? token.colorPrimaryBg
                    : token.colorFillQuaternary,
                  color: token.colorText,
                }}
              >
                <strong>
                  {'①②③④⑤⑥'[i]} {stageNames[key]}
                </strong>
                <div
                  style={{
                    marginTop: 4,
                    fontSize: 12,
                    color:
                      s?.status === 'passed'
                        ? token.colorSuccessText
                        : s?.status === 'blocked' || s?.status === 'rejected'
                          ? token.colorErrorText
                          : token.colorTextSecondary,
                  }}
                >
                  {s ? stageLabel(s) : '未启用'}
                </div>
              </button>
            );
          })}
        </nav>
      )}
      {current && (
        <StageDetails
          key={current.stageId + ':' + current.version}
          stage={current}
          room={room}
          agents={agents}
          catalog={catalog}
          disabled={disabled}
          run={run}
        />
      )}
      {previous.length > 0 && (
        <details>
          <summary>查看前序阶段证据</summary>
          {previous.map((s) => (
            <div key={s.stageId}>
              <strong>{stageNames[s.stageKey]}</strong>
              <DeliveryEvidence stage={s} />
              <StageChecklist
                items={room.checklistsByStageId[s.stageId] ?? []}
                disabled
                save={async () => false}
              />
            </div>
          ))}
        </details>
      )}
      <Space wrap style={{ marginTop: 12 }}>
        {!current && <span>尚未初始化阶段，请选择调度策略。</span>}
        {catalog.templates.feedback}
        <Select
          aria-label="项目室调度策略"
          disabled={disabled}
          style={{ width: 180 }}
          size="small"
          placeholder="选择调度策略"
          options={catalog.templateOptions}
          value={selected}
          onChange={select}
        />
        <Popconfirm
          title="按所选模板初始化阶段？"
          description="请确认当前进度，切换策略可能重新初始化阶段。"
          okText="确认应用"
          cancelText="取消"
          onConfirm={async () => {
            if (
              selected &&
              (await run(() =>
                api.applyTemplate(id, {
                  templateId: selected,
                  expectedTaskVersion: room.task.version,
                }),
              ))
            ) {
              choose(undefined);
              select(undefined);
            }
          }}
        >
          <Button size="small" disabled={disabled || !selected}>
            应用模板
          </Button>
        </Popconfirm>
        <Button size="small" onClick={retry}>
          刷新阶段
        </Button>
      </Space>
    </Card>
  );
}
