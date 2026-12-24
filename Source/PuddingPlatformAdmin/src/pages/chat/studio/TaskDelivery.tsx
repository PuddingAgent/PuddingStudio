import React from 'react';
import { Alert, Button, Spin } from 'antd';
import { DeliverableProvider } from '../documents/DeliverableProvider';
import { Attachment } from './TaskDiscussion';
import { Body } from './NodeConversation';
import { who } from './TaskInbox';
import type { Studio } from './StudioContext';
import type { Delivery, DiscussionApi, Post } from './discussionApi';

import { DeliveryReceipt } from '@/components/tasks/DeliveryReceipt';
import { TaskAuthor } from '@/components/tasks/TaskAuthor';
import { plainText } from '@/taskPresentation';
export { checkProgress, useDelivery } from '@/components/tasks/useDelivery';

export function TaskDelivery({
  studio,
  data,
  api,
  name,
  execution,
  discuss,
  edit,
}: {
  studio: Studio;
  data?: Delivery;
  api: DiscussionApi;
  name: (id: string) => string;
  execution: () => void;
  discuss: () => void;
  edit?: () => void;
}) {
  const page = studio.tabs.current.page;
  const target = page.kind === 'detail' ? page.inboxTarget : undefined;
  if (!data?.posts) return <Spin aria-label="正在读取本次交付" />;
  const candidates = data.posts.filter((post) => post.deliverable);
  const files = data.posts.filter((post) => !post.deliverable);
  const current = target && (target.kind === 'gap' || target.kind === 'accept');
  const changed =
    current &&
    (target.workspace !== studio.workspaceId ||
      target.version !== data.taskVersion ||
      (target.kind === 'accept' && (target.requestId !== data.verificationId || !data.canAccept)));
  const postRow = (post: Post) => (
    <article key={post.commentId} className="ps-delivery-item">
      <div className="ps-meta">
        <TaskAuthor post={post} workspaceId={studio.workspaceId} agents={studio.agents}
          agentStatuses={studio.agentStatuses} workingAgentIds={studio.workingAgentIds} />
        <time>{new Date(post.createdAtUtc).toLocaleString('zh-CN')}</time>
      </div>
      {post.content && <Body text={post.content} workspaceId={studio.workspaceId} />}
      {post.fileName && <Attachment post={post} api={api} />}
    </article>
  );
  return (
    <DeliverableProvider workspaceId={studio.workspaceId} key={data.verificationId || data.taskVersion}>
      {changed && (
        <Alert
          type="warning"
          message="本次交付已变化，请重新核对待处理事项。"
          action={<Button onClick={() => studio.open('tasks')}>返回待我确认</Button>}
        />
      )}
      <section aria-label="本次交付" className="ps-brief">
        <DeliveryReceipt data={data} name={name} />
        {data.gap && (
          <section className="ps-gap" aria-label="验收缺口">
            <strong>验收缺口</strong>
            <div>{plainText(data.gap, '请核对本版材料和执行记录。')}</div>
            {!changed && target?.kind === 'gap' && (
              <div>
                {target.agentId
                  ? '请由 ' + who(studio, target) + ' 补交材料。'
                  : '请由工作区负责人指派执行者补交材料。'}
              </div>
            )}
            {edit && (
              <Button type="link" onClick={edit}>
                补充验收标准
              </Button>
            )}
            <Button type="link" onClick={execution}>
              查看执行记录
            </Button>
          </section>
        )}
        <h3>待核验候选</h3>
        {candidates.map(postRow)}
        {!candidates.length && <div>暂无待核验材料。</div>}
        <h3>普通附件</h3>
        {files.map(postRow)}
        {!files.length && <div>暂无普通附件。</div>}
        {!data.posts.length && !data.checks.some(c => c.passed) && (
          <Button type="link" onClick={execution}>
            暂无交付物，可前往执行记录查看进展
          </Button>
        )}
        <Button type="link" onClick={discuss}>
          前往讨论提交材料
        </Button>
      </section>
    </DeliverableProvider>
  );
}
