import { plainText, systemLabel } from '@/taskPresentation';
import {
  ApiOutlined,
  DeleteOutlined,
  PlusOutlined,
  ReloadOutlined,
  RetweetOutlined,
  SendOutlined,
  ThunderboltOutlined,
} from '@ant-design/icons';
import {
  App,
  Button,
  Empty,
  Input,
  Modal,
  Popconfirm,
  Select,
  Space,
  Spin,
  Switch,
  Tabs,
  Tag,
  Typography,
} from 'antd';
import dayjs from 'dayjs';
import React, { useCallback, useEffect, useState } from 'react';
import {
  deleteCustomEvent,
  deleteCustomHook,
  deletePipelineTrigger,
  dispatchPipelineEvent,
  listCustomEvents,
  listCustomHooks,
  listPipelineDefinitions,
  listPipelineDeliveries,
  listPipelineTriggers,
  upsertCustomEvent,
  upsertCustomHook,
  upsertPipelineTrigger,
} from '@/services/platform/pipelineApi';
import {
  normalizeSourceKind,
  SOURCE_KIND_LABELS,
  type PipelineTriggerSourceKind,
  type TaskPipelineCustomEventRecord,
  type TaskPipelineCustomHookRecord,
  type TaskPipelineDefinitionRecord,
  type TaskPipelineTriggerDeliveryRecord,
  type TaskPipelineTriggerRecord,
} from '@/services/platform/pipelineTypes';

const { Text } = Typography;
const { TextArea } = Input;

const BUILTIN_EVENT_TYPES = [
  'task.created',
  'issue.collected',
  'github.issue.opened',
  'github.pr.opened',
  'pipeline.run.completed',
  'pipeline.run.failed',
  'workflow.main_agent.completed',
];

export interface WorkflowEventsHubViewProps {
  workspaceId: string;
  onJumpToRun?: (runId: string) => void;
}

/**
 * 事件与 Hook 中心（R4）：
 * 1. 上游事件源目录与触发器路由规则管理；
 * 2. 用户自定义事件与可复用生命周期 Hook 库；
 * 3. 实时事件投递审计流与一键模拟/重放演练台。
 */
export const WorkflowEventsHubView: React.FC<WorkflowEventsHubViewProps> = ({
  workspaceId,
  onJumpToRun,
}) => {
  const { message } = App.useApp();

  const [loading, setLoading] = useState(true);
  const [definitions, setDefinitions] = useState<TaskPipelineDefinitionRecord[]>([]);
  const [triggers, setTriggers] = useState<TaskPipelineTriggerRecord[]>([]);
  const [customEvents, setCustomEvents] = useState<TaskPipelineCustomEventRecord[]>([]);
  const [customHooks, setCustomHooks] = useState<TaskPipelineCustomHookRecord[]>([]);
  const [deliveries, setDeliveries] = useState<TaskPipelineTriggerDeliveryRecord[]>([]);

  // 新建触发器弹窗
  const [triggerModalOpen, setTriggerModalOpen] = useState(false);
  const [trigId, setTrigId] = useState('');
  const [trigGraphId, setTrigGraphId] = useState<string | undefined>();
  const [trigSource, setTrigSource] = useState<PipelineTriggerSourceKind>('internalDomain');
  const [trigEventType, setTrigEventType] = useState('task.created');
  const [trigFilterKey, setTrigFilterKey] = useState('');
  const [trigFilterVal, setTrigFilterVal] = useState('');

  // 新建自定义事件弹窗
  const [eventModalOpen, setEventModalOpen] = useState(false);
  const [evtType, setEvtType] = useState('');
  const [evtName, setEvtName] = useState('');
  const [evtDesc, setEvtDesc] = useState('');
  const [evtSample, setEvtSample] = useState('{\n  "issueId": "ISS-101",\n  "severity": "high"\n}');

  // 新建 Hook 弹窗
  const [hookModalOpen, setHookModalOpen] = useState(false);
  const [hkId, setHkId] = useState('');
  const [hkName, setHkName] = useState('');
  const [hkLifecycle, setHkLifecycle] = useState('onCompleted');
  const [hkAction, setHkAction] = useState('emitEvent');
  const [hkTargetEvt, setHkTargetEvt] = useState('');
  const [hkDesc, setHkDesc] = useState('');

  // 演练台状态
  const [simSource, setSimSource] = useState<PipelineTriggerSourceKind>('internalDomain');
  const [simEventType, setSimEventType] = useState('task.created');
  const [simPayload, setSimPayload] = useState('{\n  "title": "修复并发状态竞态",\n  "taskType": "bugfix"\n}');
  const [dispatching, setDispatching] = useState(false);

  const loadAll = useCallback(async () => {
    setLoading(true);
    try {
      const [defs, trigs, evts, hooks, dels] = await Promise.all([
        listPipelineDefinitions(workspaceId),
        listPipelineTriggers(workspaceId),
        listCustomEvents(workspaceId),
        listCustomHooks(workspaceId),
        listPipelineDeliveries(workspaceId, 40),
      ]);
      setDefinitions(defs);
      setTriggers(trigs);
      setCustomEvents(evts);
      setCustomHooks(hooks);
      setDeliveries(dels);
    } catch (err) {
      message.error(plainText(err instanceof Error ? err.message : '加载事件与 Hook 数据失败'));
    } finally {
      setLoading(false);
    }
  }, [workspaceId, message]);

  useEffect(() => {
    void loadAll();
  }, [loadAll]);

  const allEventTypeOptions = Array.from(
    new Set([...customEvents.map((e) => e.eventType), ...BUILTIN_EVENT_TYPES]),
  ).map((et) => ({ value: et, label: et }));

  const handleSaveTrigger = async () => {
    if (!trigGraphId || !trigEventType.trim()) {
      message.warning('请选择目标 Workflow 并填写事件类型');
      return;
    }
    try {
      const filter: Record<string, string> = {};
      if (trigFilterKey.trim() && trigFilterVal.trim()) {
        filter[trigFilterKey.trim()] = trigFilterVal.trim();
      }
      await upsertPipelineTrigger(workspaceId, {
        triggerId: trigId.trim() || `trig-${Date.now().toString(36)}`,
        graphId: trigGraphId,
        sourceKind: trigSource,
        sourceAdapter: trigSource === 'webhook' ? 'http_hook' : 'event_hub',
        eventType: trigEventType.trim(),
        filter,
        enabled: true,
      });
      setTriggerModalOpen(false);
      message.success('触发规则已保存');
      await loadAll();
    } catch (err) {
      message.error(plainText(err instanceof Error ? err.message : '保存触发规则失败'));
    }
  };

  const handleSaveCustomEvent = async () => {
    if (!evtType.trim() || !evtName.trim()) {
      message.warning('请填写事件标识与显示名称');
      return;
    }
    try {
      await upsertCustomEvent(workspaceId, {
        eventType: evtType.trim(),
        displayName: evtName.trim(),
        description: evtDesc.trim(),
        samplePayloadJson: evtSample.trim() || '{}',
      });
      setEventModalOpen(false);
      message.success(`自定义事件「${evtType.trim()}」已注册`);
      await loadAll();
    } catch (err) {
      message.error(plainText(err instanceof Error ? err.message : '保存自定义事件失败'));
    }
  };

  const handleSaveCustomHook = async () => {
    if (!hkName.trim()) {
      message.warning('请填写 Hook 名称');
      return;
    }
    try {
      await upsertCustomHook(workspaceId, {
        hookId: hkId.trim() || `hook-${Date.now().toString(36)}`,
        name: hkName.trim(),
        lifecycleEvent: hkLifecycle,
        action: hkAction,
        targetEventType: hkTargetEvt.trim() || null,
        description: hkDesc.trim(),
        enabled: true,
      });
      setHookModalOpen(false);
      message.success('自定义 Hook 已保存');
      await loadAll();
    } catch (err) {
      message.error(plainText(err instanceof Error ? err.message : '保存 Hook 失败'));
    }
  };

  const handleDispatch = async (
    eventType: string,
    sourceKind: PipelineTriggerSourceKind,
    payloadStr: string,
  ) => {
    setDispatching(true);
    try {
      const parsed = payloadStr.trim() ? JSON.parse(payloadStr) : undefined;
      const attrs: Record<string, string> = {};
      if (parsed && typeof parsed === 'object') {
        for (const [k, v] of Object.entries(parsed as Record<string, unknown>)) {
          if (typeof v === 'string' || typeof v === 'number' || typeof v === 'boolean') {
            attrs[k] = String(v);
          }
        }
      }
      const res = await dispatchPipelineEvent(workspaceId, {
        sourceKind,
        sourceAdapter: 'events_hub_console',
        eventType,
        payload: parsed,
        attributes: attrs,
      });
      message.success(
        res.triggeredRunIds.length > 0
          ? `事件已路由，拉起 ${res.triggeredRunIds.length} 条 Workflow Run`
          : '事件已记录（无匹配启用的触发规则）',
      );
      await loadAll();
    } catch (err) {
      message.error(plainText(err instanceof Error ? err.message : '派发事件失败'));
    } finally {
      setDispatching(false);
    }
  };

  if (loading && triggers.length === 0 && customEvents.length === 0) {
    return (
      <div style={{ height: '100%', display: 'flex', alignItems: 'center', justifyContent: 'center' }}>
        <Spin />
      </div>
    );
  }

  return (
    <div
      data-testid="workflow-events-hub"
      style={{
        height: '100%',
        minHeight: 0,
        display: 'flex',
        flexDirection: 'column',
        gap: 10,
        overflowY: 'auto',
      }}
    >
      <Tabs
        defaultActiveKey="rules"
        tabBarExtraContent={
          <Button size="small" icon={<ReloadOutlined />} onClick={() => void loadAll()}>
            刷新
          </Button>
        }
        items={[
          {
            key: 'rules',
            label: `触发规则与事件源 (${triggers.length})`,
            children: (
              <Space direction="vertical" size={12} style={{ width: '100%' }}>
                {/* 上游事件源全景卡片 */}
                <div
                  style={{
                    display: 'grid',
                    gridTemplateColumns: 'repeat(auto-fill, minmax(210px, 1fr))',
                    gap: 8,
                  }}
                >
                  {[
                    { kind: 'internalDomain', badge: '已就绪', color: 'green', desc: '任务创建、组件 Hook、流水线状态变更' },
                    { kind: 'webhook', badge: '可接入', color: 'blue', desc: 'GitHub Issue/PR Webhook、通用 HTTP Hook' },
                    { kind: 'channel', badge: '可模拟/扩展', color: 'orange', desc: '飞书/钉钉/Slack 渠道消息、邮箱、MQTT' },
                    { kind: 'explicitCommand', badge: '已就绪', color: 'purple', desc: '主代理 manage_pipeline 工具与前端显式触发' },
                  ].map((src) => (
                    <div
                      key={src.kind}
                      style={{
                        padding: '10px 12px',
                        borderRadius: 10,
                        background: 'var(--pudding-chat-surface)',
                        border: '1px solid var(--pudding-chat-border)',
                      }}
                    >
                      <div style={{ display: 'flex', justifyContent: 'space-between', alignItems: 'center', marginBottom: 4 }}>
                        <Text strong style={{ fontSize: 12.5 }}>
                          {SOURCE_KIND_LABELS[src.kind]}
                        </Text>
                        <Tag color={src.color} style={{ marginInlineEnd: 0, fontSize: 10.5 }}>
                          {src.badge}
                        </Tag>
                      </div>
                      <Text type="secondary" style={{ fontSize: 11.5 }}>
                        {src.desc}
                      </Text>
                    </div>
                  ))}
                </div>

                {/* 触发规则路由列表 */}
                <div
                  style={{
                    padding: 12,
                    borderRadius: 10,
                    background: 'var(--pudding-chat-surface)',
                    border: '1px solid var(--pudding-chat-border)',
                  }}
                >
                  <div style={{ display: 'flex', justifyContent: 'space-between', alignItems: 'center', marginBottom: 10 }}>
                    <Text strong>事件 → Workflow 触发规则路由表</Text>
                    <Button
                      size="small"
                      type="primary"
                      icon={<PlusOutlined />}
                      onClick={() => {
                        setTrigId('');
                        setTrigGraphId(definitions[0]?.graphId);
                        setTrigEventType(allEventTypeOptions[0]?.value ?? 'task.created');
                        setTrigFilterKey('');
                        setTrigFilterVal('');
                        setTriggerModalOpen(true);
                      }}
                      data-testid="events-add-trigger-btn"
                    >
                      新建触发规则
                    </Button>
                  </div>

                  {triggers.length === 0 ? (
                    <Empty image={Empty.PRESENTED_IMAGE_SIMPLE} description="暂无触发规则，点击右上角创建「事件 ➔ Workflow」自动路由。" />
                  ) : (
                    <Space direction="vertical" size={8} style={{ width: '100%' }}>
                      {triggers.map((t) => {
                        const def = definitions.find((d) => d.graphId === t.graphId);
                        const sk = normalizeSourceKind(t.sourceKind);
                        return (
                          <div
                            key={t.triggerId}
                            style={{
                              padding: '10px 12px',
                              borderRadius: 8,
                              background: 'var(--pudding-chat-bg)',
                              border: '1px solid var(--pudding-chat-border)',
                              display: 'flex',
                              alignItems: 'center',
                              justifyContent: 'space-between',
                              gap: 10,
                              flexWrap: 'wrap',
                            }}
                          >
                            <Space size={8} wrap>
                              <Tag color="blue">{SOURCE_KIND_LABELS[sk] ?? sk}</Tag>
                              <Tag color="geekblue">
                                <ThunderboltOutlined /> {systemLabel(t.eventType)}
                              </Tag>
                              {Object.entries(t.filter ?? {}).map(([k, v]) => (
                                <Tag key={k}>
                                  {k}={v}
                                </Tag>
                              ))}
                              <span style={{ color: 'var(--pudding-chat-text-muted)' }}>➔</span>
                              <Text strong>{def?.title ?? t.graphId}</Text>
                            </Space>

                            <Space size={8}>
                              <Switch
                                size="small"
                                checked={t.enabled}
                                onChange={async (checked) => {
                                  await upsertPipelineTrigger(workspaceId, {
                                    ...t,
                                    enabled: checked,
                                  });
                                  await loadAll();
                                }}
                              />
                              <Popconfirm
                                title="确认删除该触发规则？"
                                onConfirm={async () => {
                                  await deletePipelineTrigger(workspaceId, t.triggerId);
                                  await loadAll();
                                }}
                              >
                                <Button size="small" type="text" danger icon={<DeleteOutlined />} />
                              </Popconfirm>
                            </Space>
                          </div>
                        );
                      })}
                    </Space>
                  )}
                </div>
              </Space>
            ),
          },
          {
            key: 'registry',
            label: `自定义事件与 Hook 库 (${customEvents.length + customHooks.length})`,
            children: (
              <div style={{ display: 'grid', gridTemplateColumns: '1fr 1fr', gap: 12 }}>
                {/* 自定义事件 */}
                <div
                  style={{
                    padding: 12,
                    borderRadius: 10,
                    background: 'var(--pudding-chat-surface)',
                    border: '1px solid var(--pudding-chat-border)',
                  }}
                >
                  <div style={{ display: 'flex', justifyContent: 'space-between', alignItems: 'center', marginBottom: 10 }}>
                    <Text strong>
                      <ThunderboltOutlined /> 自定义事件目录 ({customEvents.length})
                    </Text>
                    <Button
                      size="small"
                      type="primary"
                      icon={<PlusOutlined />}
                      onClick={() => {
                        setEvtType('');
                        setEvtName('');
                        setEvtDesc('');
                        setEventModalOpen(true);
                      }}
                      data-testid="events-add-custom-event-btn"
                    >
                      新建事件
                    </Button>
                  </div>
                  {customEvents.length === 0 ? (
                    <Empty image={Empty.PRESENTED_IMAGE_SIMPLE} description="暂无自定义事件，可新建供 Workflow 组件发射与订阅。" />
                  ) : (
                    <Space direction="vertical" size={8} style={{ width: '100%' }}>
                      {customEvents.map((e) => (
                        <div
                          key={e.eventType}
                          style={{
                            padding: '8px 10px',
                            borderRadius: 8,
                            background: 'var(--pudding-chat-bg)',
                            border: '1px solid var(--pudding-chat-border)',
                          }}
                        >
                          <div style={{ display: 'flex', justifyContent: 'space-between', alignItems: 'center' }}>
                            <Space size={6}>
                              <Tag color="magenta" style={{ marginInlineEnd: 0 }}>
                                {systemLabel(e.eventType)}
                              </Tag>
                              <Text strong style={{ fontSize: 12.5 }}>{e.displayName}</Text>
                            </Space>
                            <Button
                              size="small"
                              type="text"
                              danger
                              icon={<DeleteOutlined />}
                              onClick={async () => {
                                await deleteCustomEvent(workspaceId, e.eventType);
                                await loadAll();
                              }}
                            />
                          </div>
                          {e.description && (
                            <Text type="secondary" style={{ fontSize: 11.5, display: 'block', marginTop: 4 }}>
                              {e.description}
                            </Text>
                          )}
                        </div>
                      ))}
                    </Space>
                  )}
                </div>

                {/* 可复用 Hook */}
                <div
                  style={{
                    padding: 12,
                    borderRadius: 10,
                    background: 'var(--pudding-chat-surface)',
                    border: '1px solid var(--pudding-chat-border)',
                  }}
                >
                  <div style={{ display: 'flex', justifyContent: 'space-between', alignItems: 'center', marginBottom: 10 }}>
                    <Text strong>
                      <ApiOutlined /> 可复用 Hook 库 ({customHooks.length})
                    </Text>
                    <Button
                      size="small"
                      type="primary"
                      icon={<PlusOutlined />}
                      onClick={() => {
                        setHkId('');
                        setHkName('');
                        setHkLifecycle('onCompleted');
                        setHkAction('emitEvent');
                        setHkTargetEvt(customEvents[0]?.eventType ?? '');
                        setHkDesc('');
                        setHookModalOpen(true);
                      }}
                      data-testid="events-add-custom-hook-btn"
                    >
                      新建 Hook
                    </Button>
                  </div>
                  {customHooks.length === 0 ? (
                    <Empty image={Empty.PRESENTED_IMAGE_SIMPLE} description="暂无可复用 Hook，创建后可在 Workflow 组件生命周期中挂载。" />
                  ) : (
                    <Space direction="vertical" size={8} style={{ width: '100%' }}>
                      {customHooks.map((h) => (
                        <div
                          key={h.hookId}
                          style={{
                            padding: '8px 10px',
                            borderRadius: 8,
                            background: 'var(--pudding-chat-bg)',
                            border: '1px solid var(--pudding-chat-border)',
                          }}
                        >
                          <div style={{ display: 'flex', justifyContent: 'space-between', alignItems: 'center' }}>
                            <Space size={6}>
                              <Text strong style={{ fontSize: 12.5 }}>{h.name}</Text>
                              <Tag color="purple" style={{ marginInlineEnd: 0 }}>{h.lifecycleEvent}</Tag>
                              {h.targetEventType && <Tag color="magenta">{h.targetEventType}</Tag>}
                            </Space>
                            <Button
                              size="small"
                              type="text"
                              danger
                              icon={<DeleteOutlined />}
                              onClick={async () => {
                                await deleteCustomHook(workspaceId, h.hookId);
                                await loadAll();
                              }}
                            />
                          </div>
                          {h.description && (
                            <Text type="secondary" style={{ fontSize: 11.5, display: 'block', marginTop: 4 }}>
                              {h.description}
                            </Text>
                          )}
                        </div>
                      ))}
                    </Space>
                  )}
                </div>
              </div>
            ),
          },
          {
            key: 'stream',
            label: `实时事件流与演练台 (${deliveries.length})`,
            children: (
              <div style={{ display: 'grid', gridTemplateColumns: '340px minmax(0, 1fr)', gap: 12 }}>
                {/* 演练台 */}
                <div
                  style={{
                    padding: 12,
                    borderRadius: 10,
                    background: 'var(--pudding-chat-surface)',
                    border: '1px solid var(--pudding-chat-border)',
                  }}
                >
                  <Text strong style={{ display: 'block', marginBottom: 10 }}>
                    模拟事件派发演练台
                  </Text>
                  <Space direction="vertical" size={8} style={{ width: '100%' }}>
                    <Select
                      size="small"
                      style={{ width: '100%' }}
                      value={simSource}
                      onChange={(v) => setSimSource(v as PipelineTriggerSourceKind)}
                      options={Object.entries(SOURCE_KIND_LABELS).map(([k, v]) => ({
                        value: k,
                        label: v,
                      }))}
                    />
                    <Select
                      size="small"
                      showSearch
                      style={{ width: '100%' }}
                      value={simEventType}
                      onChange={setSimEventType}
                      options={allEventTypeOptions}
                    />
                    <TextArea
                      rows={5}
                      value={simPayload}
                      onChange={(e) => setSimPayload(e.target.value)}
                      style={{ fontFamily: 'monospace', fontSize: 12 }}
                    />
                    <Button
                      type="primary"
                      block
                      icon={<SendOutlined />}
                      loading={dispatching}
                      onClick={() => void handleDispatch(simEventType, simSource, simPayload)}
                      data-testid="events-dispatch-test-btn"
                    >
                      派发事件到路由总线
                    </Button>
                  </Space>
                </div>

                {/* 历史投递日志 */}
                <div
                  style={{
                    padding: 12,
                    borderRadius: 10,
                    background: 'var(--pudding-chat-surface)',
                    border: '1px solid var(--pudding-chat-border)',
                  }}
                >
                  <Text strong style={{ display: 'block', marginBottom: 10 }}>
                    事件投递与命中审计流
                  </Text>
                  {deliveries.length === 0 ? (
                    <Empty image={Empty.PRESENTED_IMAGE_SIMPLE} description="暂无事件投递记录" />
                  ) : (
                    <Space direction="vertical" size={8} style={{ width: '100%' }}>
                      {deliveries.map((d) => (
                        <div
                          key={d.idempotencyKey}
                          style={{
                            padding: '8px 10px',
                            borderRadius: 8,
                            background: 'var(--pudding-chat-bg)',
                            border: '1px solid var(--pudding-chat-border)',
                          }}
                        >
                          <div style={{ display: 'flex', justifyContent: 'space-between', alignItems: 'center', gap: 8, flexWrap: 'wrap' }}>
                            <Space size={6} wrap>
                              <Tag color="geekblue">{systemLabel(d.eventType, '工作流事件')}</Tag>
                              <Tag>{d.sourceAdapter || normalizeSourceKind(d.sourceKind)}</Tag>
                              <Text type="secondary" style={{ fontSize: 11.5 }}>
                                {dayjs(d.occurredAtUtc).format('MM-DD HH:mm:ss')}
                              </Text>
                            </Space>
                            <Space size={6}>
                              {d.triggeredRunIds.map((rid) => (
                                <Button
                                  key={rid}
                                  size="small"
                                  type="link"
                                  style={{ padding: 0 }}
                                  onClick={() => onJumpToRun?.(rid)}
                                >
                                  查看 Run {rid.slice(0, 10)}
                                </Button>
                              ))}
                              <Button
                                size="small"
                                icon={<RetweetOutlined />}
                                onClick={() =>
                                  void handleDispatch(
                                    d.eventType || 'task.created',
                                    d.sourceKind,
                                    d.payloadJson ?? '{}',
                                  )
                                }
                              >
                                重放
                              </Button>
                            </Space>
                          </div>
                          {d.payloadJson && (
                            <details><summary>查看事件内容</summary>
                              <pre style={{ whiteSpace: 'pre-wrap' }}>{d.payloadJson}</pre>
                            </details>
                          )}
                        </div>
                      ))}
                    </Space>
                  )}
                </div>
              </div>
            ),
          },
        ]}
      />

      {/* 新建触发规则弹窗 */}
      <Modal
        title="新建事件触发规则"
        open={triggerModalOpen}
        onCancel={() => setTriggerModalOpen(false)}
        onOk={() => void handleSaveTrigger()}
        okText="保存规则"
      >
        <Space direction="vertical" size={10} style={{ width: '100%' }}>
          <Select
            style={{ width: '100%' }}
            value={trigSource}
            onChange={(v) => setTrigSource(v as PipelineTriggerSourceKind)}
            options={Object.entries(SOURCE_KIND_LABELS).map(([k, v]) => ({ value: k, label: v }))}
          />
          <Input
            value={trigEventType}
            onChange={(e) => setTrigEventType(e.target.value)}
            placeholder="监听的事件类型（如 task.created / issue.collected）"
          />
          <Select
            style={{ width: '100%' }}
            placeholder="选择触发后启动的 Workflow 模板"
            value={trigGraphId}
            onChange={setTrigGraphId}
            options={definitions.map((d) => ({ value: d.graphId, label: `${d.title} (v${d.currentRevision})` }))}
          />
          <Space style={{ width: '100%' }}>
            <Input
              placeholder="可选过滤属性 Key（如 taskType）"
              value={trigFilterKey}
              onChange={(e) => setTrigFilterKey(e.target.value)}
            />
            <Input
              placeholder="等于值（如 bugfix）"
              value={trigFilterVal}
              onChange={(e) => setTrigFilterVal(e.target.value)}
            />
          </Space>
        </Space>
      </Modal>

      {/* 新建自定义事件弹窗 */}
      <Modal
        title="注册自定义事件"
        open={eventModalOpen}
        onCancel={() => setEventModalOpen(false)}
        onOk={() => void handleSaveCustomEvent()}
        okText="保存事件"
      >
        <Space direction="vertical" size={10} style={{ width: '100%' }}>
          <Input
            placeholder="事件标识（如 issue.triaged）"
            value={evtType}
            onChange={(e) => setEvtType(e.target.value)}
          />
          <Input
            placeholder="中文名称（如 Issue 分拣完成）"
            value={evtName}
            onChange={(e) => setEvtName(e.target.value)}
          />
          <Input
            placeholder="用途说明（可选）"
            value={evtDesc}
            onChange={(e) => setEvtDesc(e.target.value)}
          />
          <TextArea
            rows={4}
            value={evtSample}
            onChange={(e) => setEvtSample(e.target.value)}
            style={{ fontFamily: 'monospace', fontSize: 12 }}
          />
        </Space>
      </Modal>

      {/* 新建自定义 Hook 弹窗 */}
      <Modal
        title="创建可复用生命周期 Hook"
        open={hookModalOpen}
        onCancel={() => setHookModalOpen(false)}
        onOk={() => void handleSaveCustomHook()}
        okText="保存 Hook"
      >
        <Space direction="vertical" size={10} style={{ width: '100%' }}>
          <Input
            placeholder="Hook 名称（如 审查打回告警通知）"
            value={hkName}
            onChange={(e) => setHkName(e.target.value)}
          />
          <Select
            style={{ width: '100%' }}
            value={hkLifecycle}
            onChange={setHkLifecycle}
            options={[
              { value: 'onEnter', label: '进入组件时 (onEnter)' },
              { value: 'onCompleted', label: '完成交接时 (onCompleted)' },
              { value: 'onRejected', label: '审批打回时 (onRejected)' },
              { value: 'onFailed', label: '失败熔断时 (onFailed)' },
              { value: 'onNeedHuman', label: '等待人工介入时 (onNeedHuman)' },
            ]}
          />
          <Select
            style={{ width: '100%' }}
            value={hkAction}
            onChange={setHkAction}
            options={[
              { value: 'emitEvent', label: '发射自定义事件 (emitEvent)' },
              { value: 'notifyMainAgent', label: '通知主代理 (notifyMainAgent)' },
            ]}
          />
          <Input
            placeholder="发射的目标事件名（如 review.rejected.alert）"
            value={hkTargetEvt}
            onChange={(e) => setHkTargetEvt(e.target.value)}
          />
          <Input
            placeholder="说明（可选）"
            value={hkDesc}
            onChange={(e) => setHkDesc(e.target.value)}
          />
        </Space>
      </Modal>
    </div>
  );
};
