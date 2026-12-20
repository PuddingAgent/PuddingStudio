import { keepMention, type Mention } from './taskMarkdown';
import type { InboxRequest } from './useTaskInbox';
import { request } from '@umijs/max';

export type Post = {
  sequence: number;
  commentId: string;
  authorKind: 'agent' | 'user' | 'system';
  authorId?: string;
  content: string;
  createdAtUtc: string;
  replyTo?: string;
  mention?: string;
  deliverable: boolean;
  fileName?: string;
  fileSize: number;
};
export type PostDraft = {
  sending?: boolean;
  content?: string;
  file?: File;
  reply?: Post;
  mention?: Mention;
  deliverable?: boolean;
};
export type Delivery = {
  taskId: string;
  taskVersion: number;
  deliveryVersion?: number;
  snapshotAtUtc: string;
  verificationId?: string;
  isComplete: boolean;
  canAccept: boolean;
  checking?: boolean;
  gap?: string;
  checks: {
    id: string;
    requirement: string;
    passed: boolean;
    source: string;
    conclusion: string;
    evidenceRefs: string[];
  }[];
  requests: InboxRequest[];
  participants: number;
  posts?: Post[];
};
export type TaskHistory = {
  checks?: {
    checkRecordId: string;
    criterionId: string;
    updatedAtUtc: string;
    status: string;
    iterationNo: number;
    failureCode?: string;
  }[];
  rounds?: {
    assignmentId: string;
    executionId?: string;
    startedAtUtc?: string;
    boundAtUtc: string;
    worktree?: string;
    branch?: string;
  }[];
  workflow?: {
    eventId: string;
    runId: string;
    nodeId?: string;
    actor: string;
    summary: string;
    title: string;
    occurred: number;
  }[];
  events: {
    eventId: string;
    decisionCode?: string;
    kind: string;
    createdAtUtc: string;
    agentId?: string;
  }[];
  assignments: {
    attemptId: string;
    attemptNumber: number;
    agentId: string;
    status: string;
    createdAtUtc: string;
    releasedAtUtc?: string;
  }[];
};
type PostPage = { items: Post[]; before?: number };

export function discussionApi(workspace: string, id: string) {
  const base =
    '/api/workspaces/' +
    encodeURIComponent(workspace) +
    '/tasks/' +
    encodeURIComponent(id);
  const posts = base + '/discussion';
  const entry = (post: Post) =>
    posts + '/' + encodeURIComponent(post.commentId);
  return {
    read: (before?: number): Promise<PostPage> =>
      request(posts, { params: { before } }),
    delivery: (includePosts: boolean): Promise<Delivery> =>
      request(base + '/deliverables', { params: { includePosts }, skipErrorHandler: true }),
    history: (): Promise<TaskHistory> => request(base + '/history'),
    publish: (draft: PostDraft): Promise<Post> => {
      const data = new FormData();
      data.append('content', draft.content?.trim() || '');
      if (draft.file) data.append('file', draft.file);
      if (draft.reply) data.append('replyTo', draft.reply.commentId);
      const content = draft.content || '';
      const mention = keepMention(content, content, draft.mention);
      if (mention) data.append('mention', mention.id);
      if (draft.deliverable) data.append('deliverable', 'true');
      return request(posts, { method: 'POST', data });
    },
    invite: (post: Post) =>
      request(entry(post) + '/invite', { method: 'POST' }),
    file: (post: Post): Promise<Blob> =>
      request(entry(post) + '/file', { responseType: 'blob' }),
  };
}
export type DiscussionApi = ReturnType<typeof discussionApi>;

export function mergePosts(old: Post[], incoming: Post[]) {
  const byId = new Map(old.map((p) => [p.commentId, p]));
  incoming.forEach((p) => byId.set(p.commentId, p));
  return [...byId.values()].sort((a, b) => a.sequence - b.sequence);
}
