import React, { useEffect, useState } from 'react';
import { useModel } from '@umijs/max';
import { Button } from 'antd';
import type { TaskDto } from '../../workspace-tasks/types';
import { taskChatClient, type OwnerTurn } from '../client/taskChatClient';
import { getConversationMessageContent } from '../client/conversationOpenApi';
import { readFullMessageContent } from '../client/conversationSnapshotAdapter';
import { SurfaceMessageList } from '../components/SurfaceMessageList';
import { EmbeddedChatSurface, type SurfaceSlotProps } from '../surface/EmbeddedChatSurface';
import { createChatSessionRuntime, type ChatRuntime } from '../surface/useChatSessionRuntime';
import { discussionApi } from './discussionApi';

// Accepted inputs may precede or follow the first stream frame. The transcript wins on refresh.
const Accepted = React.createContext<OwnerTurn[]>([]);
const TaskStopped = React.createContext<boolean>(false);
function OwnerProgress({ turn, busy, cancel }: {
  turn: OwnerTurn;
  busy: boolean;
  cancel: (id: string) => Promise<boolean>;
}) {
  const [requested, setRequested] = useState(false);
  const { assistant, ownerPhase, turnId } = turn;
  const cancelling = requested || ownerPhase === 'cancelling';
  const queued = ownerPhase === 'queued';
  const label = cancelling ? '正在取消…'
    : assistant.approvalCard ? '等待你确认工具操作'
    : assistant.planCard ? '等待你确认计划'
    : queued ? busy ? '排队中，等待上一轮结束' : '排队中，等待负责人开始处理'
    : ownerPhase === 'recovering' ? '执行中断，正在等待恢复'
    : ownerPhase === 'tool' ? '等待工具返回结果' : '生成中…';
  return <div style={{ display: 'flex', alignItems: 'center', gap: 8, paddingInline: 8 }}>
    <span role="status" style={{ overflowWrap: 'anywhere' }}>
      {queued && turn.userMessage.text ? `“${turn.userMessage.text.slice(0, 20)}” ` : ''}{label}
    </span>
    {!cancelling && <Button size="small" onClick={async () => {
      setRequested(true);
      if (!await cancel(turnId)) setRequested(false);
    }}>{queued ? '取消排队' : '停止生成'}</Button>}
  </div>;
}

function OwnerMessages(props: SurfaceSlotProps<OwnerTurn>) {
  const { session } = props;
  const accepted = React.useContext(Accepted);
  const taskStopped = React.useContext(TaskStopped);
  const [full, setFull] = useState<Record<string, string>>({});
  const [failed, setFailed] = useState('');
  const turns = session.turns.slice();
  for (const row of accepted) {
    const index = turns.findIndex(t => t.turnId === row.turnId);
    if (index < 0) turns.push(row);
    else if (!turns[index].userMessage.text)
      turns[index] = { ...turns[index], userMessage: row.userMessage };
  }
  const expand = async (id: string, message: string) => {
    try {
      const body = await readFullMessageContent(id, message, 512 * 1024, getConversationMessageContent);
      if (!body) throw new Error();
      setFull(old => ({ ...old, [message]: body }));
      setFailed('');
    } catch { setFailed(message); }
  };
  const visible = turns.map(turn => {
      const { assistant, userMessage } = turn;
      const answer = assistant.expandMessageId && full[assistant.expandMessageId];
      const text = userMessage.expandMessageId && full[userMessage.expandMessageId];
      const locallySent = accepted.some(r => r.turnId === turn.turnId);
      const staleStreaming =
        taskStopped &&
        !locallySent &&
        (assistant.isStreaming ||
          assistant.status === 'streaming' ||
          assistant.status === 'thinking' ||
          assistant.status === 'executing');
      const nextAssistant = staleStreaming
        ? {
            ...assistant,
            isStreaming: false,
            status: 'cancelled' as const,
            executionError:
              assistant.executionError || '本轮执行已停止，已保留中断前的内容。',
            ...(answer ? { answerMarkdown: answer, expandMessageId: undefined } : {}),
          }
        : answer
          ? { ...assistant, answerMarkdown: answer, expandMessageId: undefined }
          : assistant;
      if (!answer && !text && !staleStreaming) return turn;
      return {
        ...turn,
        userMessage: text ? { ...userMessage, text, expandMessageId: undefined } : userMessage,
        assistant: nextAssistant,
      };
    });
  const active = visible.filter(t => t.assistant.isStreaming && t.ownerPhase);
  const busy = active.some(t => t.ownerPhase !== 'queued');
  const cancel = session.actions?.cancelTurn;
  return <>
    {failed && <Button onClick={() => void expand(session.sessionId!, failed)}>全文加载失败，点击重试</Button>}
    <SurfaceMessageList {...props} expandMessage={expand} session={{ ...session, turns: visible }} />
    {cancel && active.length > 0 && <div style={{ maxHeight: '35%', overflowY: 'auto', flexShrink: 0 }}>
      {active.map(turn => <OwnerProgress key={turn.turnId} turn={turn} busy={busy} cancel={cancel} />)}
    </div>}
  </>;
}

type Binding = { workspaceId: string; taskId: string; agentId: string; sessionId?: string };
function Conversation({ user, binding, fullHeight, ownerCard, taskStopped }: {
  user: string;
  binding: Binding;
  fullHeight?: boolean;
  ownerCard?: React.ReactNode;
  taskStopped?: boolean;
}) {
  const { workspaceId, taskId, agentId } = binding;
  const [sent, setSent] = useState<OwnerTurn[]>([]);
  const stopped = React.useRef(taskStopped);
  stopped.current = taskStopped;
  const [runtime, setRuntime] = useState<ChatRuntime<OwnerTurn>>();
  useEffect(() => {
    const submitted = new Set<string>();
    const client = taskChatClient(workspaceId, taskId, agentId, row => {
      submitted.add(row.turnId);
      setSent(rows => [...rows, row]);
    }, turnId => !!stopped.current && !submitted.has(turnId));
    const pool = createChatSessionRuntime(user, client);
    setRuntime(pool);
    return () => pool.dispose();
  }, [user, workspaceId, taskId, agentId]);
  return runtime ? (
    <div style={{ display: 'flex', flexDirection: 'column', gap: 10, minWidth: 0 }}>
      {ownerCard}
      <div style={{ height: fullHeight ? 'clamp(420px, 64vh, 840px)' : 'clamp(340px, 48vh, 680px)', minWidth: 0 }}>
        <TaskStopped.Provider value={!!taskStopped}>
          <Accepted.Provider value={sent}>
            <EmbeddedChatSurface runtime={runtime} variant="embedded" label="与任务负责人对话"
              header={<strong>与任务负责人对话</strong>} MessageList={OwnerMessages}
              binding={{ ...binding, scope: 'task' }}
              isSendShortcut={e => e.key === 'Enter' && (e.ctrlKey || e.metaKey)} />
          </Accepted.Provider>
        </TaskStopped.Provider>
      </div>
    </div>
  ) : null;
}

function Owner({ workspaceId, task, fullHeight, ownerCard }: {
  workspaceId: string;
  task: TaskDto;
  fullHeight?: boolean;
  ownerCard?: React.ReactNode;
}) {
  const { initialState } = useModel('@@initialState');
  const user = initialState?.currentUser?.userid || initialState?.currentUser?.name;
  const { taskId, activeAssignmentId, ownerChat, ownerProfile } = task;
  // isComplete describes the assignment lookup. A separate user turn may still be active.
  const taskStopped = !!ownerProfile?.isReclaimed || task.blockerKind === 'execution_stopped'
    || ['Completed', 'Cancelled', 'Closed', 'Failed', 'Archived'].includes(task.status);
  const [binding, setBinding] = useState<Binding | undefined>(() => {
    const reply = task.executionView?.ownerReply;
    if (!activeAssignmentId && reply) return { workspaceId, taskId, agentId: reply.agentId };
    if (ownerChat) return { workspaceId, taskId, agentId: ownerChat.agentId, sessionId: ownerChat.sessionId };
    if (!activeAssignmentId && ownerProfile?.lifecycle === 'TaskBound' && ownerProfile.isReclaimed)
      return { workspaceId, taskId, agentId: ownerProfile.agentId };
    return undefined;
  });
  const [failed, setFailed] = useState(false);
  const [revision, retry] = React.useReducer(n => n + 1, 0);
  useEffect(() => {
    if (binding || !activeAssignmentId) return;
    let live = true;
    setFailed(false);
    void discussionApi(workspaceId, taskId).history().then(history => {
      const current = history.assignments.find(a => a.attemptId === activeAssignmentId && !a.releasedAtUtc);
      if (live && current?.agentId.startsWith('crew.'))
        setBinding({ workspaceId, taskId, agentId: current.agentId });
    }).catch(() => { if (live) setFailed(true); });
    return () => { live = false; };
  }, [binding, workspaceId, taskId, activeAssignmentId, revision]);
  if (failed) return <Button onClick={retry}>负责人加载失败，点击重试</Button>;
  if (!binding || !user) return null;
  return (
    <Conversation
      key={user}
      user={user}
      binding={binding}
      fullHeight={fullHeight}
      ownerCard={ownerCard}
      taskStopped={taskStopped}
    />
  );
}

export default function TaskOwnerChat(props: {
  workspaceId: string;
  task: TaskDto;
  fullHeight?: boolean;
  ownerCard?: React.ReactNode;
}) {
  const { task, workspaceId } = props;
  const reply = task.executionView?.ownerReply;
  if (workspaceId !== task.workspaceId || (!reply && !task.ownerChat && !task.activeAssignmentId && !task.ownerProfile?.isReclaimed)) return null;
  if (task.ownerChat && task.activeAssignmentId && task.ownerChat.assignmentId !== task.activeAssignmentId)
    return null;
  return <Owner key={JSON.stringify([workspaceId, task.taskId, task.activeAssignmentId ?? reply?.assignmentId ??
    task.ownerChat?.assignmentId ?? task.ownerProfile?.agentId])} {...props} />;
}
