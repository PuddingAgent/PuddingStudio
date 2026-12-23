import React, { useEffect, useState } from 'react';
import { useModel } from '@umijs/max';
import { Button } from 'antd';
import type { TaskDto } from '../../workspace-tasks/types';
import type { ChatTurn } from '../types';
import { taskChatClient } from '../client/taskChatClient';
import { getConversationMessageContent } from '../client/conversationOpenApi';
import { readFullMessageContent } from '../client/conversationSnapshotAdapter';
import { SurfaceMessageList } from '../components/SurfaceMessageList';
import { EmbeddedChatSurface, type SurfaceSlotProps } from '../surface/EmbeddedChatSurface';
import { createChatSessionRuntime, type ChatRuntime } from '../surface/useChatSessionRuntime';
import { discussionApi } from './discussionApi';

// Accepted inputs may precede or follow the first stream frame. The transcript wins on refresh.
const Accepted = React.createContext<ChatTurn[]>([]);
function OwnerMessages(props: SurfaceSlotProps<ChatTurn>) {
  const { session } = props;
  const accepted = React.useContext(Accepted);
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
  return <>
    {failed && <Button onClick={() => void expand(session.sessionId!, failed)}>全文加载失败，点击重试</Button>}
    <SurfaceMessageList {...props} expandMessage={expand} session={{ ...session, turns: turns.map(turn => {
      const { assistant, userMessage } = turn;
      const answer = assistant.expandMessageId && full[assistant.expandMessageId];
      const text = userMessage.expandMessageId && full[userMessage.expandMessageId];
      return !answer && !text ? turn : {
        ...turn,
        userMessage: text ? { ...userMessage, text, expandMessageId: undefined } : userMessage,
        assistant: answer ? { ...assistant, answerMarkdown: answer, expandMessageId: undefined } : assistant,
      };
    }) }} />
  </>;
}

type Binding = { workspaceId: string; taskId: string; agentId: string; sessionId?: string };
function Conversation({ user, binding, taskStopped }: { user: string; binding: Binding; taskStopped: boolean }) {
  const { workspaceId, taskId, agentId } = binding;
  const [sent, setSent] = useState<ChatTurn[]>([]);
  const stopped = React.useRef(taskStopped);
  stopped.current = taskStopped;
  const [runtime, setRuntime] = useState<ChatRuntime<ChatTurn>>();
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
    <div style={{ height: 'clamp(340px, 48vh, 680px)', minWidth: 0 }}>
      <Accepted.Provider value={sent}>
        <EmbeddedChatSurface runtime={runtime} variant="embedded" label="与任务负责人对话"
          header={<strong>与任务负责人对话</strong>} MessageList={OwnerMessages}
          binding={{ ...binding, scope: 'task' }}
          isSendShortcut={e => e.key === 'Enter' && (e.ctrlKey || e.metaKey)} />
      </Accepted.Provider>
    </div>
  ) : null;
}

function Owner({ workspaceId, task }: { workspaceId: string; task: TaskDto }) {
  const { initialState } = useModel('@@initialState');
  const user = initialState?.currentUser?.userid || initialState?.currentUser?.name;
  const { taskId, activeAssignmentId, ownerChat, ownerProfile } = task;
  const taskStopped = !!ownerProfile?.isReclaimed || task.blockerKind === 'execution_stopped'
    || ['Completed', 'Cancelled', 'Closed', 'Failed', 'Archived'].includes(task.status)
    || (!!task.executionView?.isComplete && task.executionView.activeExecutions.length === 0);
  const [binding, setBinding] = useState<Binding | undefined>(() => {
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
  return <Conversation key={user} user={user} binding={binding} taskStopped={taskStopped} />;
}

export default function TaskOwnerChat(props: { workspaceId: string; task: TaskDto }) {
  const { task, workspaceId } = props;
  if (workspaceId !== task.workspaceId || (!task.ownerChat && !task.activeAssignmentId && !task.ownerProfile?.isReclaimed)) return null;
  if (task.ownerChat && task.activeAssignmentId && task.ownerChat.assignmentId !== task.activeAssignmentId)
    return null;
  return <Owner key={JSON.stringify([workspaceId, task.taskId, task.activeAssignmentId ?? task.ownerChat?.assignmentId ?? task.ownerProfile?.agentId])} {...props} />;
}
