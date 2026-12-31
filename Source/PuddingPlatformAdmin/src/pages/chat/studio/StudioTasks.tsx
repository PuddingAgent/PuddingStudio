import { errorContent } from '@/components/RecoveryMessage';
import React, { useEffect, useState } from 'react';
import {
  Alert,
  Button,
  Drawer,
  Input,
  Modal,
  Popconfirm,
  Select,
  Space,
  Spin,
} from 'antd';
import { CheckOutlined, ReloadOutlined } from '@ant-design/icons';
import { createTask, getTask } from '@/services/platform/api';
import { type TaskDto } from '@/contracts/tasks';
import {
  approvePipelineNode,
  cancelPipelineRun,
  getPipelineRun,
  listPipelineDefinitions,
  listPipelineRuns,
  pausePipelineRun,
  rejectPipelineNode,
  resumePipelineRun,
  sendPipelineNodeMessage,
  startPipelineRun,
} from '@/services/platform/pipelineApi';
import {
  NODE_STATUS_LABELS,
  normalizeNodeStatus,
  normalizeRunStatus,
  RUN_STATUS_LABELS,
} from '@/services/platform/taskStatus';
import {
  type TaskPipelineRunRecord as Run,
  type TaskPipelineDefinitionRecord,
} from '@/services/platform/pipelineTypes';
import { FlowCard, useLiveRun } from './FlowCard';
import { finished, needsApproval, needsUser } from './runState';
import { NodeConversation } from './NodeConversation';
import { usePictureQueue } from '@/components/tasks/taskPictures';
import { TaskMarkdownEditor } from './TaskMarkdownEditor';
import { TaskRoom, type TaskRoomTools } from './TaskRoom';
import './discussion.less';
import type { Studio } from './useStudioState';
import type { TaskEditorDrawer as Editor } from '../../workspace-tasks/TaskEditorDrawer';

export type TaskTools = TaskRoomTools & {
  TaskEditorDrawer: React.ComponentType<React.ComponentProps<typeof Editor>>;
};

function WorkflowLaunch({ studio, task }: { studio: Studio; task?: TaskDto }) {
  const [title, setTitle] = useState(task?.title || '');
  const [prompt, setPrompt] = useState(task?.description || '');
  const [definitions, setDefinitions] =
    useState<TaskPipelineDefinitionRecord[]>();
  const [loadError, setLoadError] = useState(false);
  const [reload, setReload] = useState(0);
  const [graphId, setGraphId] = useState<string>();
  const [preview, setPreview] = useState<string>();
  const pictures = usePictureQueue();
  const [saving, setSaving] = useState(false);
  const [error, setError] = useState('');
  const [created, setCreated] = useState(task);
  useEffect(() => {
    let alive = true;
    setLoadError(false);
    void listPipelineDefinitions(studio.workspaceId, true)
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
  const playbooks = definitions?.filter(d => d.graphId.startsWith('pudding-playbook-')) || [];
  const workflows = definitions?.filter(d => !playbooks.includes(d));
  const template = definitions?.find((d) => d.graphId === graphId);
  const step = template?.document?.nodes.find((n) => n.nodeId === preview);
  const save = async () => {
    if (pictures.uploading || saving) return;
    if (!title.trim()) {
      setError('写下这次要完成的任务。');
      return;
    }
    if (!graphId) {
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
          autoDispatchEnabled: false,
        });
        setCreated(saved);
        studio.remember(saved);
      }
      const run = await startPipelineRun(studio.workspaceId, {
        taskId: saved.taskId,
        graphId,
        title: saved.title,
        initialPrompt: prompt.trim() || saved.title,
        rootSessionId:
          !task && studio.tabs.current.page.kind === 'chat'
            ? studio.sessionId || undefined
            : undefined,
      });
      studio.update(run);
      if (studio.sessionId && run.rootSessionId === studio.sessionId) {
        studio.choose(run.runId);
        studio.close();
      } else studio.open('details', saved, undefined, run.runId);
    } catch {
      setError(
        saved
          ? '任务已保留。暂时无法确认启动结果，请先查看任务详情，避免重复运行。'
          : '任务未能创建，请检查工作区和连接后重试。',
      );
    } finally {
      setSaving(false);
    }
  };
  return (
    <Modal
      open
      title="运行工作流"
      centered
      width={template?.document?.nodes?.length ? 'min(980px, 94vw)' : 680}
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
          placeholder="想讨论或解决什么问题？"
          value={title}
          disabled={!!created || saving}
          onChange={(e) => setTitle(e.target.value)}
          maxLength={160}
        />
        <TaskMarkdownEditor pending={pictures.pending}
          studio={studio}
          label="任务说明"
          placeholder="补充背景、限制或验收标准（可选）"
          value={prompt}
          onChange={setPrompt}
          disabled={saving}
        />
        {playbooks.length > 0 && (
          <section aria-label="内置协作剧本">
            <strong>选择协作剧本</strong>
            <div style={{ display: 'grid', gap: 8, gridTemplateColumns: 'repeat(auto-fit,minmax(min(100%,175px),1fr))', marginTop: 8 }}>
              {playbooks.map(book => (
                <Button key={book.graphId} disabled={saving} aria-pressed={graphId === book.graphId}
                  type={graphId === book.graphId ? 'primary' : 'default'}
                  style={{ height: 'auto', whiteSpace: 'normal', textAlign: 'left', padding: 12, alignItems: 'start', justifyContent: 'flex-start' }}
                  onClick={() => { setGraphId(book.graphId); setPreview(undefined); }}>
                  <span style={{ display: 'grid', gap: 6 }}>
                    <strong>{book.title}</strong>
                    <span style={{ fontSize: 12 }}>{book.objective}</span>
                  </span>
                </Button>
              ))}
            </div>
          </section>
        )}
        {(!playbooks.length || !!workflows?.length) && <Select
          aria-label="工作流"
          value={template && playbooks.includes(template) ? undefined : graphId}
          allowClear
          disabled={saving}
          loading={!definitions && !loadError}
          placeholder={playbooks.length ? '或选择已有工作流' : '选择工作流'}
          onChange={(id) => {
            setGraphId(id);
            setPreview(undefined);
          }}
          options={workflows?.map((d) => ({
            value: d.graphId,
            label: d.title,
          }))}
          notFoundContent={
            <Button type="link" onClick={studio.workflows}>
              去编排第一个工作流
            </Button>
          }
        />}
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
            message={errorContent(error)}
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
              ? !task &&
                studio.tabs.current.page.kind === 'chat' &&
                studio.sessionId
                ? '在当前对话中跟踪进度'
                : '可在任务面板查看进度'
              : '选择工作流后可预览步骤'}
          </span>
          <Button className="ps-primary" disabled={pictures.uploading} loading={saving} onClick={save}>
            {graphId ? '启动工作流' : '运行工作流'}
          </Button>
        </div>
      </div>
    </Modal>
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
  const draftKey = JSON.stringify([
    id,
    node?.nodeId,
    node?.attempt,
    needsApproval(state) ? state : 'message',
  ]);
  const note = studio.drafts[draftKey] || '';
  const setNote = (value: string) =>
    studio.setDrafts((old) => ({ ...old, [draftKey]: value }));
  useEffect(() => {
    reject(false);
    setError(false);
  }, [node?.nodeId, state, id]);
  const perform = async (action: () => Promise<Run>, consume = false) => {
    if (busy) return;
    setBusy(true);
    setError(false);
    try {
      apply(await action());
      if (consume)
        studio.setDrafts((old) =>
          old[draftKey] === note ? { ...old, [draftKey]: '' } : old,
        );
      reject(false);
    } catch {
      setError(true);
    } finally {
      setBusy(false);
    }
  };
  const phase = normalizeRunStatus(run.status);
  const running =
    state === 'running' &&
    phase === 'active' &&
    ['subagent', 'mainagent'].includes(String(node?.kind).toLowerCase());
  const submit = (action: () => Promise<Run>) => perform(action, true);
  return (
    <>
      <div className="ps-row">
        <strong>{RUN_STATUS_LABELS[phase]}</strong>
        <Space wrap>
          {!finished(run) && (
            <Popconfirm
              title="终止整个工作流？"
              description="本次运行和子流程将停止，任务保持开放。已完成的操作不会撤销。"
              styles={{ root: { maxWidth: 'calc(100vw - 40px)' } }}
              okText="确认终止"
              okButtonProps={{ danger: true, disabled: busy }}
              cancelText="返回"
              disabled={busy}
              onConfirm={() => perform(() => cancelPipelineRun(ws, id))}
            >
              <Button danger type="text" disabled={busy}>
                终止工作流
              </Button>
            </Popconfirm>
          )}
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
      <FlowCard
        studio={studio}
        run={run}
        expanded
        selected={node?.nodeId}
        inspect={select}
      />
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
          <NodeConversation
            key={node.nodeId}
            node={node}
            run={run}
            studio={studio}
            showReview={needsUser(state) || state === 'failed'}
          />
          {!finished(run) && (needsUser(state) || running) && (
            <div className="ps-composer">
              {running && (
                <div className="ps-hint">
                  补充内容会送到当前节点，已开始的步骤可能稍后才会读取。
                </div>
              )}
              <Input.TextArea
                value={note}
                onChange={(e) => setNote(e.target.value)}
                disabled={busy}
                placeholder={
                  rejecting
                    ? '说明需要调整的地方'
                    : needsApproval(state)
                      ? '给这次确认加一句备注（可选）'
                      : running
                        ? '补充给「' + node.title + '」的信息'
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
                          submit(() =>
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
                          submit(() =>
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
                      submit(() =>
                        sendPipelineNodeMessage(
                          ws,
                          id,
                          node.nodeId,
                          note.trim(),
                          state === 'awaitingHumanInput',
                        ),
                      )
                    }
                  >
                    {running ? '发送补充' : '回复并继续'}
                  </Button>
                )}
              </Space>
            </div>
          )}
        </>
      )}
    </>
  );
}

function WorkflowDrawer({ studio, run }: { studio: Studio; run: Run }) {
  const [nodeId, select] = useState(studio.view?.nodeId);
  return (
    <Drawer
      open
      placement="right"
      width="min(780px, 100vw)"
      title={run.title || '工作流详情'}
      onClose={studio.close}
      classNames={{ body: 'ps-task-pane ps-workflow-panel' }}
    >
      <div className="ps-stack ps-details">
        <Review
          studio={studio}
          run={run}
          nodeId={nodeId}
          select={select}
          apply={studio.update}
        />
      </div>
    </Drawer>
  );
}

function Details({ studio, tools }: { studio: Studio; tools?: TaskTools }) {
  const { task: cached, nodeId, runId } = studio.view!;
  const [detail, setDetail] = useState<TaskDto>();
  const [ids, setIds] = useState<string[]>();
  const listed = React.useRef(false);
  const [error, setError] = useState(false);
  const [reload, setReload] = useState(0);
  const ws = studio.workspaceId;
  const page = studio.tabs.current.page;
  const target = page.kind === 'detail' ? page.inboxTarget : undefined;
  const taskId = cached?.taskId || (page.kind === 'detail' ? page.taskId : undefined);
  const task = detail && detail.workspaceId === ws && detail.taskId === taskId &&
    (!cached || detail.version > cached.version) ? detail : cached;
  useEffect(() => {
    if (!taskId || (!target && task)) return;
    if (target?.workspace && target.workspace !== ws) return;
    setError(false);
    let alive = true;
    getTask(ws, taskId)
      .then((t) => {
        if (t.workspaceId !== ws || t.taskId !== taskId) throw new Error('Task unavailable');
        if (alive) {
          setDetail(t);
          if (!cached || t.version >= cached.version) studio.remember(t);
        }
      })
      .catch(() => {
        if (alive) setError(true);
      });
    return () => {
      alive = false;
    };
  }, [ws, taskId, target, reload]);
  const { update } = studio;
  // A delayed overview poll must not replace a directly fetched request with a different attempt.
  const [exact, setExact] = useState<Run>();
  const receive = React.useCallback((snapshot: Run) => {
    if (target?.runId) {
      if (snapshot.workspaceId !== ws || snapshot.taskId !== taskId || snapshot.runId !== target.runId) return;
      setExact((old) => old && old.runId === snapshot.runId &&
        Date.parse(old.updatedAtUtc) > Date.parse(snapshot.updatedAtUtc) ? old : snapshot);
    }
    update(snapshot);
  }, [target, ws, taskId, update]);
  useEffect(() => {
    if (target && (!target.runId || target.workspace !== ws)) return;
    if (runId && ids?.includes(runId) && listed.current && !reload && !target) return;
    let alive = true;
    setError(false);
    const load = async () => {
      try {
        let result = taskId && !target ? await listPipelineRuns(ws, taskId, 200) : [];
        if (runId && !result.some((r) => r.runId === runId)) {
          const specific = await getPipelineRun(ws, runId);
          result = [specific, ...result];
        }
        if (!alive) return;
        const records = result.filter(
          (r) => r && r.workspaceId === ws && (!taskId || r.taskId === taskId),
        );
        if (runId && !records.some((r) => r.runId === runId))
          throw new Error('Run unavailable');
        listed.current = !target;
        records.forEach(receive);
        setIds(records.map((r) => r.runId));
      } catch {
        if (alive) setError(true);
      }
    };
    if (
      taskId ||
      (runId && !studio.snapshots.some((r) => r.runId === runId)) ||
      reload
    )
      void load();
    else setIds(runId ? [runId] : []);
    return () => {
      alive = false;
    };
  }, [ws, taskId, runId, receive, reload, target]);
  const currentRuns = new Set(task?.executionView?.activeExecutions.filter(e => e.nodeId).map(e => e.runId));
  const records = studio.snapshots.filter(r => ids?.includes(r.runId) && (!taskId || r.taskId === taskId))
    .sort((a, b) => Number(currentRuns.has(b.runId)) - Number(currentRuns.has(a.runId)));
  const run = target?.runId ? (exact?.runId === target.runId ? exact : undefined) : runId
    ? studio.snapshots.find(
        (r) => r.runId === runId && (!taskId || r.taskId === taskId),
      )
    : records[0];
  useEffect(() => {
    if (page.kind === 'detail' && page.section === '执行记录' && run && !runId)
      studio.tabs.selectNode(run.runId, nodeId);
  }, [page.kind === 'detail' && page.section, run?.runId, runId, nodeId]);
  useLiveRun(target?.runId || run?.runId !== studio.active?.runId ? run : undefined, receive);
  const requestedNode = run?.nodes.find((n) => n.nodeId === target?.nodeId);
  const expected = target && ({
    start: ['awaitingStartApproval'], handoff: ['awaitingHandoffApproval'],
    reply: ['awaitingHumanInput'], decision: ['failed', 'running', 'verifying'],
  } as Record<string, string[]>)[target.kind];
  const changed = target?.runId && ids && (target.version !== task?.version || !requestedNode ||
    (target.attempt != null && requestedNode.attempt !== target.attempt) ||
    !expected?.includes(normalizeNodeStatus(requestedNode.status)) ||
    (target.kind !== 'decision' && run && finished(run)));
  const canLaunch = task && !['Closed', 'Completed', 'Cancelled', 'Archived', 'Failed'].includes(task.status);
  const execution = (
    <>
      {error ? (
        <Alert
          type="warning"
          message="暂时无法读取进度"
          action={<Button onClick={() => setReload((v) => v + 1)}>重试</Button>}
        />
      ) : changed ? (
        <Alert type="info" message="这项请求已变化，请返回待我确认核对。"
          action={<Button onClick={() => studio.open('tasks')}>返回待我确认</Button>} />
      ) : target?.runId && !ids ? <Spin /> : run ? (
        <Review
          key={run.runId}
          studio={studio}
          run={run}
          nodeId={nodeId}
          select={(id) => studio.tabs.selectNode(run.runId, id)}
          apply={receive}
        />
      ) : !ids ? (
        <Spin />
      ) : task?.executionView?.ownerReply ? (
        <div className="ps-quiet">本次由负责人直接处理，未启动工作流。</div>
      ) : (
        <div className="ps-quiet">
          没有工作流运行记录。
          <Button
            type="link"
            onClick={() =>
              canLaunch
                ? studio.open('launch', task) : studio.open('tasks')
            }
          >
            {canLaunch
              ? '启动工作流' : '查看全部任务'}
          </Button>
        </div>
      )}
      {run && studio.sessionId === run.rootSessionId && (
        <Button
          type="text"
          onClick={() => {
            if (run.rootSessionId === studio.sessionId)
              studio.choose(run.runId);
            studio.tabs.activate(studio.tabs.chat);
          }}
        >
          在主对话中查看
        </Button>
      )}
    </>
  );
  if (target && target.workspace !== ws)
    return <Button onClick={() => studio.open('tasks')}>工作区已切换，返回待我确认</Button>;
  if (target && !detail) return error
    ? <Alert type="warning" message="无法读取这张任务卡。" action={<Button onClick={() => setReload((v) => v + 1)}>重试</Button>} />
    : <Spin />;
  if (task)
    return (
      <TaskRoom
        tools={tools}
        studio={studio}
        task={task}
        records={records}
        run={run}
        onRefresh={() => setReload((v) => v + 1)}
      >
        {target && !target.runId ? null : execution}
      </TaskRoom>
    );
  return (
    <div className="ps-stack ps-details">
      <div className="ps-row">
        <h2>{run?.title || '运行记录'}</h2>
        <Button onClick={() => studio.open('tasks')}>全部任务</Button>
      </div>
      {execution}
    </div>
  );
}

const testEditor: TaskTools['TaskEditorDrawer'] | undefined =
  process.env.NODE_ENV === 'test'
    ? require('../../workspace-tasks/TaskEditorDrawer').TaskEditorDrawer
    : undefined;

export default function StudioTasks({ studio, tools }: { studio: Studio; tools?: TaskTools }) {
  const TaskEditorDrawer = tools?.TaskEditorDrawer ?? testEditor;
  const { panel, task } = studio.view!;
  const kind = studio.view?.kind ?? 'requirement';
  const defaults = React.useMemo(() => ({ workItemKind: kind }), [kind]);
  if (panel === 'graph') {
    const run = studio.runs.find((r) => r.runId === studio.view?.runId);
    return run ? <WorkflowDrawer key={run.runId} studio={studio} run={run} /> : null;
  }
  if (panel === 'new' && !studio.readOnly) {
    if (!TaskEditorDrawer) throw new Error('StudioTasks requires a task editor');
    return (
      <TaskEditorDrawer open workspaceId={studio.workspaceId} agents={studio.agents}
        task={null} defaults={defaults} prefill={studio.view?.prefill}
        draftText={studio.view?.draftText} onClose={studio.close}
        onSaved={saved => {
          studio.remember(saved);
          studio.open('details', saved);
        }} />
    );
  }
  if (panel === 'launch')
    return <WorkflowLaunch studio={studio} task={task} />;
  return <Details tools={tools} key={studio.workspaceId + ':' + studio.tabs.current.key} studio={studio} />;
}
