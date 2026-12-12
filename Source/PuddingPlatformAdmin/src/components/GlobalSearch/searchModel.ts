import type {
  MessageSearchResponse,
  NoteSearchHit,
  SessionRecord,
  WorkspaceAgentDto,
} from '@/services/platform/api';
import type { TaskDto } from '@/pages/workspace-tasks/types';
import { buildChatPath } from '@/utils/workspaceNavigation';
import type { SearchScope } from './index';

export const labels = {
  history: '会话历史',
  important: '重要记忆',
  library: '记忆图书馆',
  topic: '话题',
  agent: '智能体',
  task: '任务',
};
export type Kind = keyof typeof labels;
export type Filter = Kind | 'all';
export type Hit = {
  id: string;
  kind: Kind;
  title: string;
  detail: string;
  meta: string;
  path?: string;
  task?: TaskDto;
  quote?: string;
  message?: boolean;
  excerptTitle?: boolean;
};
export const agentName = (a: WorkspaceAgentDto) => a.displayName || a.name;
const date = (value: number | string) => {
  const when = new Date(value);
  return Number.isFinite(when.getTime()) ? when.toISOString().slice(0, 10) : '';
};
// Titles imported from extracted memories can be a category instead of a title.
const memoryKinds = new Map(
  Object.entries({
    fact: '事实',
    preference: '偏好',
    decision: '决策',
    event: '事件',
    rule: '规则',
    summary: '摘要',
    insight: '心得',
    task: '任务',
    experience: '经验',
    knowledge: '知识',
  }),
);

export function resultLine(text: string) {
  return text
    .replace(/!?\[([^\]]*)\]\([^)]*\)/g, '$1')
    .replace(/^\x60{3}[\w-]*|(?:^|\s)#{1,6}\s+/gm, ' ')
    .replace(/\x60+|\*{2,}|~~/g, '')
    .replace(/^\s*(?:>|[-*+])\s+/gm, '')
    .replace(/\s+/g, ' ')
    .trim();
}

export function excerpt(text: string, term: string, size = 82) {
  const line = text.replace(/\s+/g, ' ').trim();
  if (line.length <= size) return line;
  const index = line.toLowerCase().indexOf(term.toLowerCase().split(/\s+/)[0]);
  const start = Math.max(0, index - 20);
  const end = start + Math.max(size, term.length + 28);
  return (
    (start ? '…' : '') + line.slice(start, end) + (end < line.length ? '…' : '')
  );
}

export function collectHits({
  scope,
  agents,
  sessions,
  notes,
  history,
  agentId,
  term,
  day,
}: {
  scope: SearchScope;
  agents: WorkspaceAgentDto[];
  sessions: SessionRecord[];
  notes: NoteSearchHit[];
  history?: MessageSearchResponse;
  agentId?: string;
  term: string;
  day: string;
}): Hit[] {
  const { workspaceId } = scope;
  const matches = (text?: string) =>
    !term || text?.toLowerCase().includes(term.toLowerCase());
  const items: Hit[] = [];
  const sessionsById = new Map(
    sessions
      .filter((s) => s.workspaceId === workspaceId)
      .map((s) => [s.sessionId, s]),
  );
  const names = new Map(agents.map((a) => [a.agentId, agentName(a)]));
  const owner = (s?: SessionRecord) =>
    s?.agentInstanceId ||
    (s?.principalKind === 'agent' ? s.principalId : undefined);
  const path = (sessionId: string) =>
    buildChatPath({
      workspaceId,
      sessionId,
      agentId: owner(sessionsById.get(sessionId)),
    });
  if (!day) {
    for (const s of sessionsById.values()) {
      if (!matches(s.title)) continue;
      const name = names.get(owner(s) || '');
      items.push({
        kind: 'history',
        id: 'session:' + s.sessionId,
        title: s.title || name || '未命名会话',
        detail: '',
        meta: [name !== s.title ? name : '', date(s.lastActiveAt)]
          .filter(Boolean)
          .join(' · '),
        path: path(s.sessionId),
      });
      if (items.length >= (term ? 20 : 6)) break;
    }
  }
  for (const m of history?.matches || []) {
    if (m.workspaceId !== workspaceId) continue;
    const title = sessionsById.get(m.sessionId)?.title;
    const detail = m.fullContent || m.snippet;
    items.push({
      kind: 'history',
      id: 'msg:' + m.sessionId + ':' + m.sequenceNum,
      title: excerpt(resultLine(m.snippet) || m.snippet, term),
      detail,
      meta: [title, m.day].filter(Boolean).join(' · '),
      message: true,
      path: path(m.sessionId),
      quote:
        '> ' +
        (title || '会话消息') +
        ' · ' +
        m.day +
        ' · 消息 #' +
        m.sequenceNum +
        '\n> ' +
        excerpt(m.snippet, term, 200) +
        '\n',
    });
  }
  if (day) return items;
  if (agentId) {
    for (const note of notes) {
      const kind = memoryKinds.get(note.title?.trim().toLowerCase());
      const summarize = !!kind || !note.title?.trim();
      const params = new URLSearchParams({
        workspaceId,
        agentId,
        chapterId: note.chapterId,
      });
      items.push({
        kind: note.important ? 'important' : 'library',
        id: 'note:' + note.chapterId,
        title: summarize
          ? excerpt(resultLine(note.snippet), term) || kind || '未命名记忆'
          : note.title,
        excerptTitle: summarize,
        detail: note.snippet,
        meta: [kind, names.get(agentId), date(note.updatedAt)]
          .filter(Boolean)
          .join(' · '),
        path: '/memory-library?' + params,
      });
    }
  }
  for (const t of history?.topics || []) {
    if (t.workspaceId !== workspaceId) continue;
    items.push({
      kind: 'topic',
      id: 'topic:' + t.sessionId + ':' + t.messageId,
      title: t.topicTitle,
      meta: date(t.createdAt),
      detail: sessionsById.get(t.sessionId)?.title || '',
      path: path(t.sessionId),
      quote: '> 话题「' + t.topicTitle + '」 · 消息 #' + t.messageId + '\n',
    });
  }
  for (const a of agents) {
    if (!matches(agentName(a)) && !matches(a.name) && !matches(a.agentId))
      continue;
    items.push({
      kind: 'agent',
      id: 'agent:' + a.agentId,
      title: agentName(a),
      meta: '',
      detail: a.description || '',
      path: buildChatPath({ workspaceId, agentId: a.agentId }),
    });
  }
  for (const task of scope.tasks || []) {
    if (
      task.workspaceId !== workspaceId ||
      task.status === 'Archived' ||
      (!matches(task.title) && !matches(task.description))
    )
      continue;
    items.push({
      kind: 'task',
      id: 'task:' + task.taskId,
      title: task.title,
      meta: date(task.updatedAtUtc),
      detail: task.description || '',
      task,
    });
  }
  return items;
}
