import React, { useEffect, useState } from 'react';
import { Alert, Button, Drawer, Input, Modal, Select, Space, Spin } from 'antd';
import { CheckOutlined, ReloadOutlined } from '@ant-design/icons';
import { createTask } from '@/services/platform/api';
import { type TaskDto } from '../../workspace-tasks/types';
import {
  approvePipelineNode,
  getPipelineRun,
  listPipelineDefinitions,
  listPipelineRuns,
  pausePipelineRun,
  rejectPipelineNode,
  resumePipelineRun,
  sendPipelineNodeMessage,
  startPipelineRun,
} from '../../workspace-tasks/pipelineApi';
import {
  TASK_STATUS_LABELS,
  NODE_STATUS_LABELS,
  normalizeNodeStatus,
  normalizeRunStatus,
  RUN_STATUS_LABELS,
} from '@/services/platform/taskStatus';
import {
  type TaskPipelineRunRecord as Run,
  type TaskPipelineDefinitionRecord,
} from '../../workspace-tasks/pipelineTypes';
import {
  FlowCard,
  finished,
  needsApproval,
  needsUser,
  useLiveRun,
} from './FlowCard';
import { mergeRun } from './runState';
import { type Studio } from './StudioContext';

function Launch({ studio, task }: { studio: Studio; task?: TaskDto }) {
  const { panel } = studio.view!;
  const [title, setTitle] = useState(task?.title || '');
  const [prompt, setPrompt] = useState(task?.description || '');
  const [definitions, setDefinitions] =
    useState<TaskPipelineDefinitionRecord[]>();
  const [loadError, setLoadError] = useState(false);
  const [reload, setReload] = useState(0);
  const [graphId, setGraphId] = useState<string>();
  const [preview, setPreview] = useState<string>();
  const [saving, setSaving] = useState(false);
  const [error, setError] = useState('');
  const [created, setCreated] = useState(task);
  const launchOnly = panel === 'launch';
  useEffect(() => {
    let alive = true;
    setLoadError(false);
    void listPipelineDefinitions(studio.workspaceId)
      .then((rows) => {
        if (alive) setDefinitions(rows);
      })
      .catch(() => {
        if (alive) setLoadError(true);
      });
    return () => {
      alive = false;
    };
  }, [studio.workspaceId, reload]);
  const template = definitions?.find((d) => d.graphId === graphId);
  const step = template?.document?.nodes.find((n) => n.nodeId === preview);
  const save = async () => {
    if (saving) return;
    if (!title.trim()) {
      setError('写下这次要完成的任务。');
      return;
    }
    if (launchOnly && !graphId) {
      setError('请选择一个工作流。');
      return;
    }
    setSaving(true);
    setError('');
    let saved = created;
    try {
      if (!saved) {
        saved = await createTask(studio.workspaceId, {
          title: title.trim(),
          description: prompt.trim() || undefined,
          preferredAgentId: studio.agentId,
          autoDispatchEnabled: false,
        });
        setCreated(saved);
        studio.remember(saved);
      }
      if (graphId) {
        const run = await startPipelineRun(studio.workspaceId, {
          taskId: saved.taskId,
          graphId,
          title: saved.title,
          initialPrompt: prompt.trim() || saved.title,
          rootSessionId: studio.sessionId || undefined,
        });
        studio.update(run);
        studio.choose(run.runId);
        studio.close();
      } else studio.open('details', saved);
    } catch {
      setError(
        saved
          ? '任务已保留。暂时无法确认启动结果，请先查看任务详情，避免重复运行。'
          : '任务未能创建，请检查工作空间和连接后重试。',
      );
    } finally {
      setSaving(false);
    }
  };
  return (
    <Modal
      open
      title={launchOnly ? '运行工作流' : '新任务'}
      centered
      width={template?.document?.nodes?.length ? 'min(980px, 94vw)' : 500}
      onCancel={studio.close}
      maskClosable={!saving}
      closable={!saving}
      keyboard={!saving}
      footer={null}
    >
      <div className="ps-stack">
        <Input
          autoFocus
          aria-label="任务名称"
          placeholder="要完成什么？"
          value={title}
          disabled={!!created || saving}
          onChange={(e) => setTitle(e.target.value)}
          maxLength={160}
        />
        <Input.TextArea
          aria-label="任务说明"
          placeholder="补充背景、限制或验收标准（可选）"
          value={prompt}
          onChange={(e) => setPrompt(e.target.value)}
          autoSize={{ minRows: 3, maxRows: 7 }}
          disabled={saving}
        />
        <Select
          aria-label="工作流"
          value={graphId}
          allowClear
          disabled={saving}
          loading={!definitions && !loadError}
          placeholder={launchOnly ? '选择工作流' : '仅创建任务，稍后安排工作流'}
          onChange={(id) => {
            setGraphId(id);
            setPreview(undefined);
          }}
          options={definitions?.map((d) => ({
            value: d.graphId,
            label: d.title,
          }))}
          notFoundContent={
            <Button type="link" onClick={studio.workflows}>
              去编排第一个工作流
            </Button>
          }
        />
        {template?.document?.nodes?.length ? (
          <>
            <FlowCard
              studio={studio}
              expanded
              inspect={setPreview}
              run={{
                title: template.title,
                definition: template.document,
                nodes: template.document.nodes.map((n) => ({
                  nodeId: n.nodeId,
                  title: n.title,
                  status: 'pending',
                })),
              }}
            />
            <div className="ps-copy" aria-live="polite">
              {step ? (
                <>
                  <strong>{step.title}</strong>　
                  {step.objective || '这一步没有额外说明。'}
                </>
              ) : (
                template.objective ||
                template.document.objective ||
                '点选步骤查看说明，启动后在对话中跟踪进度。'
              )}
            </div>
          </>
        ) : null}
        {loadError && (
          <Alert
            type="warning"
            message="没有加载到工作流"
            action={
              <Button onClick={() => setReload((v) => v + 1)}>重新加载</Button>
            }
          />
        )}
        {definitions?.length === 0 && (
          <Button onClick={studio.workflows}>还没有工作流，去编排</Button>
        )}
        {error && (
          <Alert
            type="error"
            message={error}
            action={
              created && (
                <Button onClick={() => studio.open('details', created)}>
                  查看任务
                </Button>
              )
            }
          />
        )}
        <div className="ps-row">
          <span className="ps-hint">
            {graphId
              ? studio.sessionId
                ? '在当前对话中跟踪进度'
                : '可在最近任务中查看进度'
              : launchOnly
                ? '选择工作流后可预览步骤'
                : '创建后不会自动执行'}
          </span>
          <Button className="ps-primary" loading={saving} onClick={save}>
            {graphId ? '启动工作流' : launchOnly ? '运行工作流' : '创建任务'}
          </Button>
        </div>
      </div>
    </Modal>
  );
}

function TaskList({ studio }: { studio: Studio }) {
  const [query, setQuery] = useState('');
  const filtered = studio.tasks.filter((t) =>
    t.title.toLowerCase().includes(query.trim().toLowerCase()),
  );
  return (
    <div className="ps-stack">
      <div className="ps-row">
        <Input
          allowClear
          placeholder="搜索已加载的任务"
          value={query}
          onChange={(e) => setQuery(e.target.value)}
        />
        <Button onClick={() => studio.open('new')}>新任务</Button>
      </div>
      {studio.failed && (
        <Alert
          message="未能读取任务"
          type="warning"
          action={<Button onClick={() => studio.fetchTasks()}>重试</Button>}
        />
      )}
      <div>
        {filtered.map((t) => (
          <button
            type="button"
            className="ps-task"
            key={t.taskId}
            onClick={() => studio.open('details', t)}
          >
            <span>{t.title}</span>
            <small>{TASK_STATUS_LABELS[t.status]}</small>
          </button>
        ))}
      </div>
      {studio.busy ? (
        <Spin />
      ) : studio.cursor ? (
        <Button onClick={() => studio.fetchTasks(studio.cursor!)}>
          加载更多任务
        </Button>
      ) : (
        !filtered.length &&
        !studio.failed && (
          <Button onClick={() => (query ? setQuery('') : studio.open('new'))}>
            {query ? '没有匹配的任务，清除搜索' : '还没有任务，创建一个'}
          </Button>
        )
      )}
      <Button onClick={studio.workflows}>打开完整工作台</Button>
    </div>
  );
}

function Review({
  run,
  studio,
  nodeId,
  select,
  apply,
}: {
  run: Run;
  studio: Studio;
  nodeId?: string;
  select: (id: string) => void;
  apply: (r: Run) => void;
}) {
  const [busy, setBusy] = useState(false);
  const [error, setError] = useState(false);
  const [note, setNote] = useState('');
  const [rejecting, reject] = useState(false);
  const node =
    run.nodes.find((n) => n.nodeId === nodeId) ??
    run.nodes.find((n) => needsUser(normalizeNodeStatus(n.status))) ??
    run.nodes.find((n) =>
      ['running', 'failed'].includes(normalizeNodeStatus(n.status)),
    ) ??
    run.nodes[0];
  const state = node && normalizeNodeStatus(node.status);
  const ws = run.workspaceId;
  const id = run.runId;
  useEffect(() => {
    setNote('');
    reject(false);
    setError(false);
  }, [node?.nodeId, state, id]);
  const perform = async (action: () => Promise<Run>) => {
    if (busy) return;
    setBusy(true);
    setError(false);
    try {
      apply(await action());
      setNote('');
      reject(false);
    } catch {
      setError(true);
    } finally {
      setBusy(false);
    }
  };
  const phase = normalizeRunStatus(run.status);
  const handoff = run.handoffs?.find((h) => h.fromNodeId === node?.nodeId);
  const objective = run.definition?.nodes.find(
    (n) => n.nodeId === node?.nodeId,
  )?.objective;
  const details = Array.from(
    new Set(
      [
        node?.lastQuestionForHuman,
        objective,
        node?.lastReply,
        node?.lastVerificationSummary,
        handoff?.summaryMarkdown,
        handoff?.downstreamMessageMarkdown,
      ].filter(Boolean),
    ),
  );
  return (
    <>
      <div className="ps-row">
        <strong>{RUN_STATUS_LABELS[phase]}</strong>
        <Space>
          {['active', 'paused'].includes(phase) && (
            <Button
              disabled={busy}
              onClick={() =>
                perform(() =>
                  (phase === 'active' ? pausePipelineRun : resumePipelineRun)(
                    ws,
                    id,
                  ),
                )
              }
            >
              {phase === 'active' ? '暂停' : '继续'}
            </Button>
          )}
          <Button
            icon={<ReloadOutlined />}
            loading={busy}
            onClick={() => perform(() => getPipelineRun(ws, id))}
          >
            刷新
          </Button>
        </Space>
      </div>
      <FlowCard studio={studio} run={run} expanded inspect={select} />
      {error && (
        <Alert
          type="error"
          message="操作结果尚未确认，刷新进度后再试。"
          action={
            <Button onClick={() => perform(() => getPipelineRun(ws, id))}>
              刷新
            </Button>
          }
        />
      )}
      {node && (
        <>
          <div className="ps-row">
            <strong>{node.title}</strong>
            <span className="ps-hint">{NODE_STATUS_LABELS[state]}</span>
          </div>
          {details.map((text) => (
            <div className="ps-copy" key={text}>
              {text}
            </div>
          ))}
          {!!handoff?.changedFiles?.length && (
            <details>
              <summary>变更文件 · {handoff.changedFiles.length}</summary>
              <pre>{handoff.changedFiles.join('\n')}</pre>
            </details>
          )}
          {!finished(run) && needsUser(state) && (
            <>
              <Input.TextArea
                value={note}
                onChange={(e) => setNote(e.target.value)}
                disabled={busy}
                placeholder={
                  rejecting
                    ? '说明需要调整的地方'
                    : needsApproval(state)
                      ? '给这次确认加一句备注（可选）'
                      : '补充信息后继续'
                }
                autoSize={{ minRows: 2, maxRows: 6 }}
              />
              <Space wrap>
                {needsApproval(state) ? (
                  rejecting ? (
                    <>
                      <Button
                        danger
                        disabled={!note.trim() || busy}
                        onClick={() =>
                          perform(() =>
                            rejectPipelineNode(
                              ws,
                              id,
                              node.nodeId,
                              note.trim(),
                            ),
                          )
                        }
                      >
                        退回并说明原因
                      </Button>
                      <Button onClick={() => reject(false)}>取消</Button>
                    </>
                  ) : (
                    <>
                      <Button
                        className="ps-primary"
                        icon={<CheckOutlined />}
                        loading={busy}
                        onClick={() =>
                          perform(() =>
                            approvePipelineNode(ws, id, node.nodeId, {
                              note: note.trim() || undefined,
                            }),
                          )
                        }
                      >
                        {state === 'awaitingStartApproval'
                          ? '确认启动'
                          : '确认交接'}
                      </Button>
                      <Button disabled={busy} onClick={() => reject(true)}>
                        调整方案
                      </Button>
                    </>
                  )
                ) : (
                  <Button
                    className="ps-primary"
                    loading={busy}
                    disabled={!note.trim()}
                    onClick={() =>
                      perform(() =>
                        sendPipelineNodeMessage(
                          ws,
                          id,
                          node.nodeId,
                          note.trim(),
                        ),
                      )
                    }
                  >
                    回复并继续
                  </Button>
                )}
              </Space>
            </>
          )}
        </>
      )}
    </>
  );
}

function Details({ studio }: { studio: Studio }) {
  const { task, nodeId } = studio.view!;
  const [selected, select] = useState(nodeId);
  const [records, setRecords] = useState<Run[]>();
  const [error, setError] = useState(false);
  const [reload, setReload] = useState(0);
  const [chosen, choose] = useState<string>();
  const apply = React.useCallback(
    (run: Run) => {
      setRecords((old) => mergeRun(old || [], run));
      studio.update(run);
    },
    [studio.update],
  );
  useEffect(() => {
    if (!task) return;
    let alive = true;
    setError(false);
    void listPipelineRuns(studio.workspaceId, task.taskId, 10)
      .then((rows) => {
        if (alive)
          setRecords(
            rows.filter(
              (r) =>
                r.taskId === task.taskId &&
                r.workspaceId === studio.workspaceId,
            ),
          );
      })
      .catch(() => {
        if (alive) setError(true);
      });
    return () => {
      alive = false;
    };
  }, [task, studio.workspaceId, reload]);
  const candidate = records?.find((r) => r.runId === chosen) || records?.[0];
  const run = task
    ? candidate && candidate.runId === studio.active?.runId
      ? studio.active
      : candidate
    : studio.active;
  useLiveRun(
    task && run?.runId !== studio.active?.runId ? run : undefined,
    apply,
  );
  return (
    <div className="ps-stack">
      <h3>{task?.title || run?.title || studio.title || '当前对话'}</h3>
      {task && (
        <>
          <span className="ps-hint">{TASK_STATUS_LABELS[task.status]}</span>
          {[
            task.description,
            task.progressSummary,
            task.blockerReason,
            task.acceptanceCriteria,
          ]
            .filter(Boolean)
            .map((text) => (
              <div key={text} className="ps-copy">
                {text}
              </div>
            ))}
        </>
      )}
      {error ? (
        <Alert
          type="warning"
          message="暂时无法读取进度"
          action={<Button onClick={() => setReload((v) => v + 1)}>重试</Button>}
        />
      ) : task && !records ? (
        <Spin />
      ) : run ? (
        <>
          {task && records && records.length > 1 && (
            <Select
              value={run.runId}
              aria-label="运行记录"
              onChange={(v) => {
                choose(v);
                select(undefined);
              }}
              options={records.map((r) => ({
                value: r.runId,
                label:
                  new Date(r.createdAtUtc).toLocaleString() + ' · ' + r.title,
              }))}
            />
          )}
          <Review
            studio={studio}
            run={run}
            nodeId={selected}
            select={select}
            apply={apply}
          />
          {task && studio.sessionId === run.rootSessionId && (
            <Button
              onClick={() => {
                studio.choose(run.runId);
                studio.close();
              }}
            >
              在对话中查看
            </Button>
          )}
        </>
      ) : (
        <>
          <span className="ps-hint">
            {studio.runError && !task
              ? '暂时无法读取工作流进度。'
              : '还没有关联的工作流。'}
          </span>
          {studio.runError && !task && (
            <Button onClick={studio.refresh}>重试</Button>
          )}
          <Button onClick={() => studio.open('launch', task)}>
            选择工作流
          </Button>
        </>
      )}
      <Button type="text" onClick={() => studio.open('tasks')}>
        查看全部任务
      </Button>
    </div>
  );
}

export default function StudioTasks({ studio }: { studio: Studio }) {
  const { panel, task } = studio.view!;
  if (panel === 'new' || panel === 'launch')
    return <Launch studio={studio} task={task} />;
  return (
    <Drawer
      open
      onClose={studio.close}
      width={panel === 'graph' ? 'min(1100px, 96vw)' : 'min(540px, 100vw)'}
      title={
        panel === 'tasks' ? '任务' : panel === 'graph' ? '工作流' : '任务详情'
      }
    >
      {panel === 'tasks' ? (
        <TaskList studio={studio} />
      ) : (
        <Details key={task?.taskId} studio={studio} />
      )}
    </Drawer>
  );
}
