import { keepMention, type Mention } from './taskMarkdown';
import type { InboxRequest } from './useTaskInbox';
import { request } from '@umijs/max';
import { taskPosts, type Post, type PostContent } from '@/components/tasks/taskPosts';
export type { Post } from '@/components/tasks/taskPosts';

export type PostDraft = Omit<PostContent, 'mention'> & {
  sending?: boolean;
  mention?: Mention;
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

export function discussionApi(workspace: string, id: string) {
  const { base, ...posts } = taskPosts(workspace, id);
  return {
    ...posts,
    delivery: (includePosts: boolean): Promise<Delivery> =>
      request(base + '/deliverables', { params: { includePosts }, skipErrorHandler: true }),
    history: (): Promise<TaskHistory> => request(base + '/history'),
    publish: (draft: PostDraft): Promise<Post> => {
      const content = draft.content || '';
      return posts.publish({ ...draft, mention: keepMention(content, content, draft.mention) });
    },
  };
}
export type DiscussionApi = ReturnType<typeof discussionApi>;
