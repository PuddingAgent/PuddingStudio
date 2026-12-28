import type { TaskEventDetail } from '@/components/tasks/taskEvent';
import { keepMention, type Mention } from './taskMarkdown';
import { request } from '@umijs/max';
import type { TaskDto } from '../../workspace-tasks/types';
import { taskPosts, type Post, type PostContent } from '@/components/tasks/taskPosts';
export type { Post } from '@/components/tasks/taskPosts';

export type PostDraft = Omit<PostContent, 'mention'> & {
  sending?: boolean;
  mention?: Mention;
};
export type { Delivery } from '@/components/tasks/taskPosts';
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
  events: (TaskEventDetail & {
    eventId: string;
    decisionCode?: string;
    kind: string;
    createdAtUtc: string;
  })[];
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
    withdraw: (expectedVersion: number, expectedAssignmentId: string): Promise<TaskDto> =>
      request(base + '/withdraw-assignment', {
        method: 'POST', data: { expectedVersion, expectedAssignmentId }, skipErrorHandler: true,
      }),
    submit: (expectedVersion: number, deliverableId: string): Promise<{ gateRunId: string }> =>
      request(base + '/submit-verification', {
        method: 'POST', data: { expectedVersion, deliverableId }, skipErrorHandler: true,
      }),
    history: (): Promise<TaskHistory> => request(base + '/history'),
    publish: (draft: PostDraft): Promise<Post> => {
      const content = draft.content || '';
      return posts.publish({ ...draft, mention: keepMention(content, content, draft.mention) });
    },
  };
}
export type DiscussionApi = ReturnType<typeof discussionApi>;
