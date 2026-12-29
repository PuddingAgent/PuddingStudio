import { useTaskBoardStyles } from './styles';
import { ResponsiveDrawer as Drawer } from '@/components/ResponsiveOverlay';
import {
  Alert,
  App,
  AutoComplete,
  Button,
  Checkbox,
  Collapse,
  Form,
  Input,
  InputNumber,
  Radio,
  Segmented,
  Select,
  Space,
  Spin,
  Switch,
  Tag,
  Typography,
} from 'antd';
import React, { useEffect, useMemo, useRef, useState } from 'react';
import type { WorkspaceAgentDto } from '@/services/platform/api';
import type { TaskPipelineDefinitionRecord } from '@/services/platform/pipelineTypes';
import {
  createWorkspaceSchedule,
  extractScheduleErrorCode,
  formatScheduleError,
  isTaskSchedulePayload,
  isWorkflowSchedulePayload,
  mapScheduleErrorCode,
  previewWorkspaceSchedule,
  SCHEDULE_ERROR_MESSAGES,
  updateWorkspaceSchedule,
  type PreviewWorkspaceScheduleResponse,
  type ScheduleCatchUpPolicyWire,
  type ScheduleConcurrencyPolicyWire,
  type WorkspaceScheduleDto,
  type WorkspaceTaskSchedulePayload,
  type WorkspaceWorkflowSchedulePayload,
} from '@/services/platform/schedulesApi';
import { plainText } from '@/taskPresentation';
import {
  buildCronFromPreset,
  COMMON_TIMEZONES,
  DEFAULT_CRON_PRESET,
  DEFAULT_SCHEDULE_TIMEZONE,
  describeCronSchedule,
  formatTimeInTimeZone,
  parseCronToPreset,
  WEEKDAY_OPTIONS,
  type CronPresetMode,
  type CronPresetState,
} from './scheduleCron';
import {
  TASK_EXECUTION_WINDOW_LABELS,
  TASK_EXECUTION_WINDOW_WIRES,
  TASK_PRIORITY_LABELS,
  TASK_PRIORITY_WIRES,
  type TaskExecutionWindowWire,
  type TaskPriorityWire,
} from './types';

const { Text } = Typography;
const { TextArea } = Input;

const PLATFORM_SINGLE_GRAPH_ID = 'authoritative-single';

type EditableHandler = 'workspace_task' | 'workspace_workflow';

interface ScheduleFormValues {
  name: string;
  description?: string;
  isEnabled: boolean;
  timeZoneId: string;
  handler: EditableHandler;
  // workspace_task
  taskTitle?: string;
  taskDescription?: string;
  taskAcceptanceCriteria?: string;
  taskPriority?: TaskPriorityWire;
  taskType?: string;
  taskPreferredAgentId?: string;
  taskExecutionWindow?: TaskExecutionWindowWire;
  taskAutoDispatchEnabled?: boolean;
  taskAllowAgentFallback?: boolean;
  // workspace_workflow
  workflowGraphId?: string;
  workflowTitleTemplate?: string;
  workflowInputJson?: string;
  // guardrails
  concurrencyPolicy: ScheduleConcurrencyPolicyWire;
  catchUpPolicy: ScheduleCatchUpPolicyWire;
}

export interface ScheduleEditorDrawerProps {
  open: boolean;
  workspaceId: string;
  schedule: WorkspaceScheduleDto | null;
  agents: WorkspaceAgentDto[];
  definitions: TaskPipelineDefinitionRecord[];
  readOnly?: boolean;
  onClose: () => void;
  onSaved: (saved: WorkspaceScheduleDto) => void;
  onConflictRefresh?: () => void;
}

interface PreviewState {
  loading: boolean;
  valid: boolean;
  alertText?: string;
  data?: PreviewWorkspaceScheduleResponse;
}

const PREVIEW_DEBOUNCE_MS = 250;

function extractPreviewFailure(res: PreviewWorkspaceScheduleResponse): string {
  const mapped = mapScheduleErrorCode(res.errorCode);
  if (mapped) return mapped;
  if (typeof res.minIntervalMinutes === 'number' && res.minIntervalMinutes < 5) {
    return SCHEDULE_ERROR_MESSAGES['schedule.interval_too_short'];
  }
  return plainText(
    res.errorMessage,
    'Cron 表达式无效或触发间隔短于 5 分钟，请调整后再保存。',
  );
}

/** 可视化定时计划创建 / 编辑抽屉（双向同步 5 段 Cron、实时未来 3 次预览、任务卡/工作流切换与防堆积护栏）。 */
export const ScheduleEditorDrawer: React.FC<ScheduleEditorDrawerProps> = ({
  open,
  workspaceId,
  schedule,
  agents,
  definitions,
  readOnly = false,
  onClose,
  onSaved,
  onConflictRefresh,
}) => {
  const { styles } = useTaskBoardStyles();
  const { message } = App.useApp();
  const [form] = Form.useForm<ScheduleFormValues>();
  const [saving, setSaving] = useState(false);
  const [cronPreset, setCronPreset] = useState<CronPresetState>(DEFAULT_CRON_PRESET);
  const [preview, setPreview] = useState<PreviewState>({
    loading: false,
    valid: false,
  });

  const previewSeqRef = useRef(0);
  const isEdit = schedule !== null;
  const isSystemSchedule = schedule?.handler === 'inspect_house';
  const effectiveReadOnly = readOnly || isSystemSchedule;
  const watchedHandler = Form.useWatch('handler', form) ?? 'workspace_task';
  const watchedTimeZone =
    Form.useWatch('timeZoneId', form) ?? DEFAULT_SCHEDULE_TIMEZONE;

  const schedulableDefinitions = useMemo(
    () =>
      definitions.filter(
        (def) => def.graphId && def.graphId !== PLATFORM_SINGLE_GRAPH_ID,
      ),
    [definitions],
  );

  const effectiveCron = useMemo(
    () => buildCronFromPreset(cronPreset),
    [cronPreset],
  );

  // 打开抽屉时初始化表单与 Cron 预设状态
  useEffect(() => {
    if (!open) return;
    if (schedule) {
      const parsedCron = parseCronToPreset(schedule.cronExpression);
      setCronPreset(parsedCron);
      const handler: EditableHandler =
        schedule.handler === 'workspace_workflow'
          ? 'workspace_workflow'
          : 'workspace_task';
      const taskPayload: Partial<WorkspaceTaskSchedulePayload> =
        isTaskSchedulePayload(schedule.handler, schedule.payload)
          ? schedule.payload
          : {};
      const workflowPayload: Partial<WorkspaceWorkflowSchedulePayload> =
        isWorkflowSchedulePayload(schedule.handler, schedule.payload)
          ? schedule.payload
          : {};

      form.setFieldsValue({
        name: schedule.name,
        description: schedule.description ?? '',
        isEnabled: schedule.isEnabled,
        timeZoneId: schedule.timeZoneId || DEFAULT_SCHEDULE_TIMEZONE,
        handler,
        taskTitle: taskPayload.title ?? '',
        taskDescription: taskPayload.description ?? '',
        taskAcceptanceCriteria: taskPayload.acceptanceCriteria ?? '',
        taskPriority: taskPayload.priority ?? 'p2',
        taskType: taskPayload.taskType ?? 'general',
        taskPreferredAgentId: taskPayload.preferredAgentId,
        taskExecutionWindow: taskPayload.executionWindow ?? 'anytime',
        taskAutoDispatchEnabled: taskPayload.autoDispatchEnabled ?? true,
        taskAllowAgentFallback: taskPayload.allowAgentFallback ?? false,
        workflowGraphId: workflowPayload.graphId,
        workflowTitleTemplate: workflowPayload.titleTemplate ?? '',
        workflowInputJson: workflowPayload.inputJson ?? '',
        concurrencyPolicy: schedule.concurrencyPolicy ?? 'forbid',
        catchUpPolicy: schedule.catchUpPolicy ?? 'skip',
      });
    } else {
      setCronPreset(DEFAULT_CRON_PRESET);
      form.setFieldsValue({
        name: '',
        description: '',
        isEnabled: true,
        timeZoneId: DEFAULT_SCHEDULE_TIMEZONE,
        handler: 'workspace_task',
        taskTitle: '',
        taskDescription: '',
        taskAcceptanceCriteria: '',
        taskPriority: 'p2',
        taskType: 'general',
        taskPreferredAgentId: undefined,
        taskExecutionWindow: 'anytime',
        taskAutoDispatchEnabled: true,
        taskAllowAgentFallback: false,
        workflowGraphId: schedulableDefinitions[0]?.graphId,
        workflowTitleTemplate: '',
        workflowInputJson: '',
        concurrencyPolicy: 'forbid',
        catchUpPolicy: 'skip',
      });
    }
  }, [open, schedule, form, schedulableDefinitions]);

  // 实时防抖调用 POST /preview 展示未来 3 次本地触发时间
  useEffect(() => {
    if (!open) return;
    const expr = effectiveCron.trim();
    if (!expr) {
      setPreview({
        loading: false,
        valid: false,
        alertText: '请输入有效的 5 段 Cron 表达式（分 时 日 月 周）。',
      });
      return;
    }

    const seq = ++previewSeqRef.current;
    setPreview((prev) => ({ ...prev, loading: true }));

    const timer = window.setTimeout(() => {
      void previewWorkspaceSchedule(workspaceId, {
        cronExpression: expr,
        timeZoneId: watchedTimeZone || DEFAULT_SCHEDULE_TIMEZONE,
        count: 3,
      })
        .then((res) => {
          if (previewSeqRef.current !== seq) return;
          const tooShort =
            typeof res.minIntervalMinutes === 'number' &&
            res.minIntervalMinutes < 5;
          const invalid =
            !res.valid ||
            tooShort ||
            res.errorCode === 'schedule.interval_too_short';
          if (invalid) {
            setPreview({
              loading: false,
              valid: false,
              alertText: extractPreviewFailure(res),
              data: res,
            });
          } else {
            setPreview({
              loading: false,
              valid: true,
              data: res,
            });
          }
        })
        .catch((err: unknown) => {
          if (previewSeqRef.current !== seq) return;
          setPreview({
            loading: false,
            valid: false,
            alertText: formatScheduleError(
              err,
              '无法校验该定时表达式，请检查格式后重试。',
            ),
          });
        });
    }, PREVIEW_DEBOUNCE_MS);

    return () => {
      window.clearTimeout(timer);
    };
  }, [open, workspaceId, effectiveCron, watchedTimeZone]);

  const handleModeChange = (nextMode: CronPresetMode) => {
    setCronPreset((prev) => {
      if (nextMode === prev.mode) return prev;
      if (nextMode === 'custom') {
        return {
          ...prev,
          mode: 'custom',
          customCron: buildCronFromPreset(prev),
        };
      }
      if (prev.mode === 'custom') {
        const parsed = parseCronToPreset(prev.customCron);
        if (parsed.mode === nextMode) {
          return parsed;
        }
      }
      const next: CronPresetState = {
        ...prev,
        mode: nextMode,
      };
      return {
        ...next,
        customCron: buildCronFromPreset(next),
      };
    });
  };

  const updatePresetFields = (patch: Partial<CronPresetState>) => {
    setCronPreset((prev) => {
      const next: CronPresetState = { ...prev, ...patch };
      if (next.mode !== 'custom') {
        next.customCron = buildCronFromPreset(next);
      }
      return next;
    });
  };

  const timeZoneOptions = useMemo(() => {
    const list = [...COMMON_TIMEZONES];
    const existing = schedule?.timeZoneId;
    if (existing && !list.some((item) => item.value === existing)) {
      list.unshift({ value: existing, label: existing });
    }
    return list;
  }, [schedule?.timeZoneId]);

  const agentOptions = useMemo(() => {
    const eligible = agents.filter(
      (agent) =>
        agent.isEnabled !== false &&
        agent.isFrozen !== true &&
        agent.lifecycle !== 'TaskBound',
    );
    const options: Array<{ value: string; label: string; disabled?: boolean }> =
      eligible.map((agent) => ({
        value: agent.agentId,
        label: agent.displayName || agent.name || agent.agentId,
      }));
    const existingPreferred =
      schedule && isTaskSchedulePayload(schedule.handler, schedule.payload)
        ? schedule.payload.preferredAgentId
        : undefined;
    if (
      existingPreferred &&
      !options.some((item) => item.value === existingPreferred)
    ) {
      const matched = agents.find((a) => a.agentId === existingPreferred);
      const baseName = matched
        ? matched.displayName || matched.name || matched.agentId
        : existingPreferred;
      options.unshift({
        value: existingPreferred,
        label: `${baseName}（当前不可用）`,
        disabled: true,
      });
    }
    return options;
  }, [agents, schedule]);

  const definitionOptions = useMemo(
    () =>
      schedulableDefinitions.map((def) => ({
        value: def.graphId,
        label: `${def.title}（版本 ${def.currentRevision}）`,
      })),
    [schedulableDefinitions],
  );

  const priorityOptions = TASK_PRIORITY_WIRES.map((value) => ({
    value,
    label: TASK_PRIORITY_LABELS[value],
  }));

  const executionWindowOptions = TASK_EXECUTION_WINDOW_WIRES.map((value) => ({
    value,
    label: TASK_EXECUTION_WINDOW_LABELS[value],
  }));

  const submitBlocked =
    effectiveReadOnly || saving || preview.loading || !preview.valid;

  const handleSubmit = async () => {
    if (submitBlocked) return;
    let values: ScheduleFormValues;
    try {
      values = await form.validateFields();
    } catch {
      return;
    }

    const cronToSave = (
      preview.data?.normalizedCron || effectiveCron
    ).trim();
    const timeZoneId = values.timeZoneId || DEFAULT_SCHEDULE_TIMEZONE;

    let payload: WorkspaceTaskSchedulePayload | WorkspaceWorkflowSchedulePayload;
    if (values.handler === 'workspace_workflow') {
      payload = {
        graphId: values.workflowGraphId ?? '',
        inputJson: values.workflowInputJson?.trim() || undefined,
        titleTemplate: values.workflowTitleTemplate?.trim() || undefined,
      };
    } else {
      payload = {
        title: (values.taskTitle ?? '').trim(),
        description: values.taskDescription?.trim() || undefined,
        acceptanceCriteria: values.taskAcceptanceCriteria?.trim() || undefined,
        priority: values.taskPriority ?? 'p2',
        taskType: values.taskType?.trim().toLowerCase() || 'general',
        preferredAgentId: values.taskPreferredAgentId || undefined,
        executionWindow: values.taskExecutionWindow ?? 'anytime',
        autoDispatchEnabled: values.taskAutoDispatchEnabled ?? true,
        allowAgentFallback: values.taskAllowAgentFallback ?? false,
      };
    }

    setSaving(true);
    try {
      const saved = isEdit && schedule
        ? await updateWorkspaceSchedule(workspaceId, schedule.scheduleId, {
            expectedRevision: schedule.revision,
            name: values.name.trim(),
            description: values.description?.trim() || undefined,
            cronExpression: cronToSave,
            timeZoneId,
            handler: values.handler,
            payload,
            catchUpPolicy: values.catchUpPolicy,
            concurrencyPolicy: values.concurrencyPolicy,
            isEnabled: values.isEnabled,
          })
        : await createWorkspaceSchedule(workspaceId, {
            name: values.name.trim(),
            description: values.description?.trim() || undefined,
            cronExpression: cronToSave,
            timeZoneId,
            handler: values.handler,
            payload,
            catchUpPolicy: values.catchUpPolicy,
            concurrencyPolicy: values.concurrencyPolicy,
            isEnabled: values.isEnabled,
          });
      message.success(isEdit ? '定时计划已更新' : '定时计划已创建');
      onSaved(saved);
      onClose();
    } catch (err) {
      message.error(formatScheduleError(err, '保存定时计划失败'));
      if (extractScheduleErrorCode(err) === 'schedule.version_conflict') {
        onConflictRefresh?.();
      }
    } finally {
      setSaving(false);
    }
  };

  const previewTimeZone =
    preview.data?.timeZoneId || watchedTimeZone || DEFAULT_SCHEDULE_TIMEZONE;

  return (
    <Drawer
      title={
        effectiveReadOnly
          ? '查看定时计划'
          : isEdit
            ? '编辑定时计划'
            : '新建定时计划'
      }
      open={open}
      onClose={() => {
        if (!saving) onClose();
      }}
      width="min(680px, 94vw)"
      destroyOnClose={false}
      extra={
        effectiveReadOnly ? (
          <Button onClick={onClose} data-testid="schedule-drawer-close-btn">
            关闭
          </Button>
        ) : (
          <Space>
            <Button disabled={saving} onClick={onClose}>
              取消
            </Button>
            <Button
              type="primary"
              loading={saving}
              disabled={submitBlocked}
              onClick={() => void handleSubmit()}
              data-testid="schedule-submit-btn"
            >
              {isEdit ? '保存修改' : '创建计划'}
            </Button>
          </Space>
        )
      }
    >
      <Form
        form={form}
        layout="vertical"
        disabled={effectiveReadOnly || saving}
        initialValues={{
          isEnabled: true,
          timeZoneId: DEFAULT_SCHEDULE_TIMEZONE,
          handler: 'workspace_task',
          taskPriority: 'p2',
          taskType: 'general',
          taskExecutionWindow: 'anytime',
          taskAutoDispatchEnabled: true,
          taskAllowAgentFallback: false,
          concurrencyPolicy: 'forbid',
          catchUpPolicy: 'skip',
        }}
      >
        <div style={{ display: 'flex', gap: 12, alignItems: 'flex-start' }}>
          <Form.Item
            name="name"
            label="计划名称"
            style={{ flex: 1 }}
            rules={[{ required: true, whitespace: true, message: '请输入计划名称' }]}
          >
            <Input
              placeholder="例如：每日晨间巡检、每周一研发周报"
              maxLength={120}
              data-testid="schedule-name-input"
            />
          </Form.Item>
          <Form.Item name="isEnabled" label="启用状态" valuePropName="checked">
            <Switch checkedChildren="启用" unCheckedChildren="停用" />
          </Form.Item>
        </div>

        <Form.Item name="description" label="计划说明（可选）">
          <Input placeholder="补充用途或背景说明" maxLength={300} />
        </Form.Item>

        {/* ── 周期与时区配置区 ────────────────────────────────────────── */}
        <div
          style={{
            padding: 12,
            borderRadius: 10,
            border: '1px solid var(--pudding-chat-border)',
            background: 'var(--pudding-chat-bg)',
            marginBottom: 16,
          }}
        >
          <div
            style={{
              display: 'flex',
              justifyContent: 'space-between',
              alignItems: 'center',
              marginBottom: 10,
              flexWrap: 'wrap',
              gap: 8,
            }}
          >
            <Text strong>执行周期</Text>
            <Tag
              color="geekblue"
              style={{
                marginInlineEnd: 0,
                fontFamily: "'Cascadia Code', 'Fira Code', monospace",
              }}
              data-testid="schedule-cron-synced-value"
            >
              {effectiveCron || '未填写'}
            </Tag>
          </div>

          <Segmented
            block
            size="small"
            disabled={effectiveReadOnly || saving}
            value={cronPreset.mode}
            onChange={(value) => handleModeChange(value as CronPresetMode)}
            data-testid="schedule-cron-mode"
            options={[
              { label: '每小时', value: 'hourly' },
              { label: '每天', value: 'daily' },
              { label: '每周', value: 'weekly' },
              { label: '每月', value: 'monthly' },
              { label: '自定义 Cron', value: 'custom' },
            ]}
            style={{ marginBottom: 12 }}
          />

          {cronPreset.mode === 'hourly' && (
            <Space align="center" wrap style={{ marginBottom: 12 }}>
              <Text>每小时第</Text>
              <InputNumber
                min={0}
                max={59}
                value={cronPreset.minute}
                aria-label="每小时分钟"
                data-testid="schedule-hourly-minute"
                onChange={(val) =>
                  updatePresetFields({ minute: typeof val === 'number' ? val : 0 })
                }
              />
              <Text>分触发</Text>
            </Space>
          )}

          {cronPreset.mode === 'daily' && (
            <Space align="center" wrap style={{ marginBottom: 12 }}>
              <Text>每天</Text>
              <InputNumber
                min={0}
                max={23}
                value={cronPreset.hour}
                aria-label="每天小时"
                data-testid="schedule-daily-hour"
                onChange={(val) =>
                  updatePresetFields({ hour: typeof val === 'number' ? val : 0 })
                }
              />
              <Text>时</Text>
              <InputNumber
                min={0}
                max={59}
                value={cronPreset.minute}
                aria-label="每天分钟"
                data-testid="schedule-daily-minute"
                onChange={(val) =>
                  updatePresetFields({ minute: typeof val === 'number' ? val : 0 })
                }
              />
              <Text>分触发</Text>
            </Space>
          )}

          {cronPreset.mode === 'weekly' && (
            <Space direction="vertical" size={10} style={{ width: '100%', marginBottom: 12 }}>
              <Checkbox.Group
                value={cronPreset.daysOfWeek}
                onChange={(checked) => {
                  const nextDays = checked.map((item) => Number(item));
                  updatePresetFields({
                    daysOfWeek: nextDays.length > 0 ? nextDays : [1],
                  });
                }}
                options={WEEKDAY_OPTIONS.map((item) => ({
                  value: item.value,
                  label: item.label,
                }))}
              />
              <Space align="center" wrap>
                <Text>触发时间</Text>
                <InputNumber
                  min={0}
                  max={23}
                  value={cronPreset.hour}
                  aria-label="每周小时"
                  data-testid="schedule-weekly-hour"
                  onChange={(val) =>
                    updatePresetFields({ hour: typeof val === 'number' ? val : 0 })
                  }
                />
                <Text>时</Text>
                <InputNumber
                  min={0}
                  max={59}
                  value={cronPreset.minute}
                  aria-label="每周分钟"
                  data-testid="schedule-weekly-minute"
                  onChange={(val) =>
                    updatePresetFields({ minute: typeof val === 'number' ? val : 0 })
                  }
                />
                <Text>分</Text>
              </Space>
            </Space>
          )}

          {cronPreset.mode === 'monthly' && (
            <Space align="center" wrap style={{ marginBottom: 12 }}>
              <Text>每月</Text>
              <InputNumber
                min={1}
                max={31}
                value={cronPreset.dayOfMonth}
                aria-label="每月日期"
                data-testid="schedule-monthly-day"
                onChange={(val) =>
                  updatePresetFields({
                    dayOfMonth: typeof val === 'number' ? val : 1,
                  })
                }
              />
              <Text>日</Text>
              <InputNumber
                min={0}
                max={23}
                value={cronPreset.hour}
                aria-label="每月小时"
                data-testid="schedule-monthly-hour"
                onChange={(val) =>
                  updatePresetFields({ hour: typeof val === 'number' ? val : 0 })
                }
              />
              <Text>时</Text>
              <InputNumber
                min={0}
                max={59}
                value={cronPreset.minute}
                aria-label="每月分钟"
                data-testid="schedule-monthly-minute"
                onChange={(val) =>
                  updatePresetFields({ minute: typeof val === 'number' ? val : 0 })
                }
              />
              <Text>分</Text>
            </Space>
          )}

          {cronPreset.mode === 'custom' && (
            <div style={{ marginBottom: 12 }}>
              <Input
                value={cronPreset.customCron}
                placeholder="输入 5 段 Cron 表达式（分 时 日 月 周），例如：0 9 * * 1-5"
                data-testid="schedule-custom-cron-input"
                style={{ fontFamily: "'Cascadia Code', 'Fira Code', monospace" }}
                onChange={(e) =>
                  updatePresetFields({ customCron: e.target.value })
                }
              />
              <Text type="secondary" style={{ fontSize: 12, display: 'block', marginTop: 4 }}>
                格式为「分 时 日 月 周」共 5 段；相邻触发间隔不得短于 5 分钟。
              </Text>
            </div>
          )}

          <Form.Item
            name="timeZoneId"
            label="时区"
            style={{ marginBottom: 12 }}
            rules={[{ required: true, message: '请选择时区' }]}
          >
            <Select
              showSearch
              optionFilterProp="label"
              options={timeZoneOptions}
              data-testid="schedule-timezone-select"
            />
          </Form.Item>

          {/* 未来 3 次本地触发时间预览 */}
          <div
            data-testid="schedule-preview-box"
            style={{
              padding: '8px 10px',
              borderRadius: 8,
              background: 'var(--pudding-chat-surface)',
              border: '1px solid var(--pudding-chat-border)',
            }}
          >
            <div
              style={{
                display: 'flex',
                justifyContent: 'space-between',
                alignItems: 'center',
                marginBottom: 6,
                gap: 8,
                flexWrap: 'wrap',
              }}
            >
              <Text strong style={{ fontSize: 12.5 }}>
                未来 3 次预计触发时间
              </Text>
              <Text type="secondary" style={{ fontSize: 12 }}>
                {describeCronSchedule(preview.data?.normalizedCron || effectiveCron)} · {previewTimeZone}
              </Text>
            </div>

            {preview.loading ? (
              <Space size={6}>
                <Spin size="small" />
                <Text type="secondary" style={{ fontSize: 12 }}>
                  正在计算触发时间…
                </Text>
              </Space>
            ) : !preview.valid ? (
              <Alert
                type="error"
                showIcon
                banner
                message={preview.alertText || '表达式校验未通过'}
                data-testid="schedule-preview-error"
              />
            ) : (
              <div data-testid="schedule-preview-occurrences">
                {(preview.data?.nextOccurrencesUtc ?? []).slice(0, 3).map((iso, index) => (
                  <div
                    key={iso}
                    style={{
                      fontSize: 12.5,
                      lineHeight: '22px',
                      fontVariantNumeric: 'tabular-nums',
                    }}
                  >
                    <Text type="secondary" style={{ marginRight: 8 }}>
                      第 {index + 1} 次
                    </Text>
                    <Text>
                      {formatTimeInTimeZone(iso, previewTimeZone, true)}
                    </Text>
                  </div>
                ))}
                {typeof preview.data?.minIntervalMinutes === 'number' && (
                  <Text
                    type="secondary"
                    style={{ fontSize: 11.5, display: 'block', marginTop: 4 }}
                  >
                    最短触发间隔：约 {preview.data.minIntervalMinutes} 分钟
                  </Text>
                )}
              </div>
            )}
          </div>
        </div>

        {/* ── 触发目标配置区 ──────────────────────────────────────────── */}
        {isSystemSchedule ? (
          <Alert
            type="info"
            showIcon
            style={{ marginBottom: 16 }}
            message="系统内置每日巡检计划"
            description="该计划由平台统一维护并自动调度，仅支持查看配置、预览触发时间与运行记录。"
            data-testid="schedule-system-target-info"
          />
        ) : (
          <>
            <Form.Item name="handler" label="触发目标">
              <Segmented
                block
                disabled={effectiveReadOnly || saving}
                data-testid="schedule-handler-switch"
                options={[
                  { label: '创建任务卡', value: 'workspace_task' },
                  { label: '触发工作流', value: 'workspace_workflow' },
                ]}
              />
            </Form.Item>

            {watchedHandler === 'workspace_task' ? (
          <div data-testid="schedule-target-task-fields">
            <Form.Item
              name="taskTitle"
              label="任务标题"
              rules={[
                { required: true, whitespace: true, message: '请输入要创建的任务标题' },
              ]}
            >
              <Input
                placeholder="例如：汇总本周交付进度与阻塞项"
                maxLength={200}
                data-testid="schedule-task-title-input"
              />
            </Form.Item>

            <Form.Item name="taskDescription" label="任务说明（可选）">
              <TextArea
                autoSize={{ minRows: 3, maxRows: 8 }}
                placeholder="补充任务背景、执行范围或输出要求"
              />
            </Form.Item>

            <Form.Item name="taskAcceptanceCriteria" label="验收标准（可选）">
              <TextArea
                autoSize={{ minRows: 2, maxRows: 6 }}
                placeholder="列出可核验的完成标准"
              />
            </Form.Item>

            <div className={styles.editorGrid2}>
              <Form.Item name="taskPriority" label="优先级">
                <Select options={priorityOptions} />
              </Form.Item>

              <Form.Item name="taskType" label="任务类型">
                <AutoComplete
                  options={[
                    { value: 'general', label: '通用' },
                    { value: 'implementation', label: '开发实现' },
                    { value: 'test', label: '测试验证' },
                    { value: 'review', label: '代码评审' },
                    { value: 'research', label: '调研分析' },
                    { value: 'documentation', label: '文档维护' },
                    { value: 'deployment', label: '发布部署' },
                    { value: 'operations', label: '运行巡检' },
                  ]}
                  placeholder="选择或输入任务类型"
                />
              </Form.Item>

              <Form.Item name="taskPreferredAgentId" label="偏好智能体（可选）">
                <Select
                  allowClear
                  showSearch
                  optionFilterProp="label"
                  options={agentOptions}
                  placeholder="留空则按工作区策略自动分配"
                />
              </Form.Item>

              <Form.Item name="taskExecutionWindow" label="执行窗口">
                <Select options={executionWindowOptions} />
              </Form.Item>
            </div>

            <Space size={24} wrap style={{ marginBottom: 14 }}>
              <Form.Item
                name="taskAutoDispatchEnabled"
                label="创建后自动调度"
                valuePropName="checked"
                style={{ marginBottom: 0 }}
              >
                <Switch checkedChildren="开启" unCheckedChildren="关闭" />
              </Form.Item>

              <Form.Item
                name="taskAllowAgentFallback"
                label="偏好智能体不可用时允许回退"
                valuePropName="checked"
                style={{ marginBottom: 0 }}
              >
                <Switch checkedChildren="允许" unCheckedChildren="禁止" />
              </Form.Item>
            </Space>
          </div>
        ) : (
          <div data-testid="schedule-target-workflow-fields">
            <Form.Item
              name="workflowGraphId"
              label="目标工作流"
              rules={[{ required: true, message: '请选择要触发的工作流' }]}
              extra={
                schedulableDefinitions.length === 0
                  ? '当前工作区暂无可用工作流，请先前往「工作流」页签创建并保存。'
                  : undefined
              }
            >
              <Select
                showSearch
                optionFilterProp="label"
                placeholder="选择当前工作区已保存的工作流"
                options={definitionOptions}
                data-testid="schedule-workflow-select"
              />
            </Form.Item>

            <Form.Item
              name="workflowTitleTemplate"
              label="运行标题模板（可选）"
              extra="支持占位符替换计划名称与本地触发时间。"
            >
              <Input
                placeholder="例如：定时触发：{{scheduleName}} ({{fireTimeLocal}})"
                maxLength={200}
              />
            </Form.Item>

            <Form.Item
              name="workflowInputJson"
              label="初始输入参数（JSON，可选）"
              rules={[
                {
                  validator: async (_, rawVal: string | undefined) => {
                    if (!rawVal?.trim()) return;
                    try {
                      JSON.parse(rawVal);
                    } catch {
                      throw new Error('请输入格式合法的 JSON 内容');
                    }
                  },
                },
              ]}
            >
              <TextArea
                autoSize={{ minRows: 3, maxRows: 8 }}
                placeholder="留空则不传初始参数；填写时需为合法 JSON 对象"
                style={{ fontFamily: "'Cascadia Code', 'Fira Code', monospace" }}
                data-testid="schedule-workflow-input-json"
              />
            </Form.Item>
          </div>
        )}
          </>
        )}

        {/* ── 防堆积与错过护栏折叠区 ──────────────────────────────────── */}
        <Collapse
          size="small"
          items={[
            {
              key: 'guardrails',
              label: '护栏设置 · 防堆积与错过补偿策略',
              forceRender: true,
              children: (
                <Space direction="vertical" size={12} style={{ width: '100%' }}>
                  <Form.Item
                    name="concurrencyPolicy"
                    label="并发防堆积策略"
                    style={{ marginBottom: 0 }}
                    extra="默认在上一轮生成的任务卡或工作流仍未结束时跳过本轮，避免重复堆积。"
                  >
                    <Radio.Group>
                      <Space direction="vertical">
                        <Radio value="forbid">上一轮未完成时跳过（推荐）</Radio>
                        <Radio value="allow">允许并行触发</Radio>
                      </Space>
                    </Radio.Group>
                  </Form.Item>

                  <Form.Item
                    name="catchUpPolicy"
                    label="错过触发策略"
                    style={{ marginBottom: 0 }}
                    extra="当服务停机或重启错过计划时刻时的补偿方式。"
                  >
                    <Radio.Group>
                      <Space direction="vertical">
                        <Radio value="skip">跳过遗漏周期（默认）</Radio>
                        <Radio value="run_once">恢复后补跑一次</Radio>
                      </Space>
                    </Radio.Group>
                  </Form.Item>
                </Space>
              ),
            },
          ]}
        />
      </Form>
    </Drawer>
  );
};

export default ScheduleEditorDrawer;
