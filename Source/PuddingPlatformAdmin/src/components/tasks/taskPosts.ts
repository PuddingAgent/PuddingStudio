import { request } from '@umijs/max';

import type { InboxRequest } from './useTaskInbox';

export type Delivery = {
  taskId: string;
  taskVersion: number;
  deliveryVersion?: number;
  snapshotAtUtc: string;
  verificationId?: string;
  isComplete: boolean;
  canAccept: boolean;
  canCompleteTodo?: boolean;
  canStopExecution?: boolean;
  checking?: boolean;
  unclaimedAgentId?: string;
  withdrawableAssignmentId?: string;
  submittableDeliverableId?: string;
  automaticChecksConfigured?: boolean;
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
  signature?: {
    reviewerAgentId: string;
    signedAtUtc: string;
    commit: string;
    fileCount: number;
    addedLines?: number;
    removedLines?: number;
    reports: { passed: number; executed: number; tests?: string[] }[];
    files?: string[];
    diff?: string;
  };
};
export type Post = {
  sequence: number;
  commentId: string;
  authorKind: 'agent' | 'user' | 'system' | 'mcp';
  authorId?: string;
  author?: {
    displayName?: string;
    username?: string;
    avatarUrl?: string;
    role?: string;
    status: 'active' | 'enabled' | 'disabled' | 'deleted' | 'unavailable';
    capabilities?: string[];
  };
  content: string;
  createdAtUtc: string;
  replyTo?: string;
  mention?: string;
  deliverable: boolean;
  fileName?: string;
  fileSize: number;
};
export type PostContent = {
  content?: string;
  file?: File;
  reply?: Post;
  mention?: { id: string };
  deliverable?: boolean;
};
type PostPage = { items: Post[]; before?: number };

export function taskPosts(workspace: string, id: string) {
  const base =
    '/api/workspaces/' +
    encodeURIComponent(workspace) +
    '/tasks/' +
    encodeURIComponent(id);
  const posts = base + '/discussion';
  const entry = (post: Post) =>
    posts + '/' + encodeURIComponent(post.commentId);
  return {
    base,
    delivery: (includePosts: boolean): Promise<Delivery> =>
      request(base + '/deliverables', { params: { includePosts }, skipErrorHandler: true }),
    read: (before?: number): Promise<PostPage> =>
      request(posts, { params: { before } }),
    publish: (draft: PostContent): Promise<Post> => {
      const data = new FormData();
      data.append('content', (draft.mention ? draft.content : draft.content?.trim()) ?? '');
      if (draft.file) data.append('file', draft.file);
      if (draft.reply) data.append('replyTo', draft.reply.commentId);
      if (draft.mention) data.append('mention', draft.mention.id);
      if (draft.deliverable) data.append('deliverable', 'true');
      return request(posts, { method: 'POST', data });
    },
    invite: (post: Post) =>
      request(entry(post) + '/invite', { method: 'POST' }),
    file: (post: Post): Promise<Blob> =>
      request(entry(post) + '/file', { responseType: 'blob' }),
  };
}
export type TaskPosts = ReturnType<typeof taskPosts>;

export function mergePosts(old: Post[], incoming: Post[]) {
  const byId = new Map(old.map((p) => [p.commentId, p]));
  for (const post of incoming) byId.set(post.commentId, post);
  return [...byId.values()].sort((a, b) => a.sequence - b.sequence);
}
