import { keepMention, type Mention } from './taskMarkdown';
import { request } from '@umijs/max';
import type { TaskDto } from '../../workspace-tasks/types';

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
export type TaskHistory = {
  events: {
    eventId: string;
    kind: string;
    createdAtUtc: string;
    agentId?: string;
  }[];
  assignments: {
    attemptId: string;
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
    history: (): Promise<TaskHistory> => request(base + '/history'),
    resolve: (expectedVersion: number): Promise<TaskDto> =>
      request(base + '/resolve-discussion', {
        method: 'POST',
        data: { expectedVersion },
      }),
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
