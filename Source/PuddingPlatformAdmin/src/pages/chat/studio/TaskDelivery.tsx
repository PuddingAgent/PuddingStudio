import React, { useContext, useEffect, useState } from 'react';
import { Alert, Button, Spin } from 'antd';
import { DeliverableProvider, OpenDeliverable } from '../documents/DeliverableProvider';
import { Attachment } from './TaskDiscussion';
import { Body } from './NodeConversation';
import { who } from './TaskInbox';
import type { Studio } from './StudioContext';
import type { Delivery, DiscussionApi, Post } from './discussionApi';
import type { TaskDto } from '../../workspace-tasks/types';

export function useDelivery(api: DiscussionApi, task: TaskDto, full: boolean, revision: number) {
  const [result, setResult] = useState<{
    api: DiscussionApi;
    version: number;
    full: boolean;
    data?: Delivery;
  }>();
  const { taskId, version } = task;
  useEffect(() => {
    let live = true;
    let timer: number;
    const read = async () => {
      try {
        const data = await api.delivery(full);
        if (
          data?.taskId !== taskId ||
          data.taskVersion !== version ||
          !Array.isArray(data.checks) ||
          !Array.isArray(data.requests) ||
          (full && !Array.isArray(data.posts))
        )
          throw new Error('Incomplete delivery');
        if (live) setResult({ api, version, full, data });
      } catch {
        if (live) setResult({ api, version, full });
      } finally {
        if (live) timer = window.setTimeout(read, 15000);
      }
    };
    void read();
    return () => {
      live = false;
      window.clearTimeout(timer);
    };
  }, [api, taskId, version, full, revision]);
  const current =
    result?.api === api && result.version === version && result.full === full ? result : undefined;
  return { delivery: current?.data, failed: !!current && !current.data?.isComplete };
}

export function checkProgress(data?: Delivery) {
  if (!data?.isComplete) return '验收进度待核实';
  if (!data.checks.length) return '暂无本版检查报告';
  return data.checks.filter((c) => c.passed).length + '/' + data.checks.length + ' 项已通过检查';
}

function Evidence({ refs }: { refs: string[] }) {
  const preview = useContext(OpenDeliverable);
  return (
    <>
      {refs.map((ref) =>
        ref.startsWith('file:') && preview ? (
          <Button key={ref} type="link" onClick={() => preview({ path: ref.slice(5) })}>
            {ref.slice(5)}
          </Button>
        ) : (
          <div key={ref}>{ref}</div>
        ),
      )}
    </>
  );
}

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
  const verified = data.checks.filter((item) => item.passed);
  const pending = data.checks.filter((item) => !item.passed);
  const current = target && (target.kind === 'gap' || target.kind === 'accept');
  const changed =
    current &&
    (target.workspace !== studio.workspaceId ||
      target.version !== data.taskVersion ||
      (target.kind === 'accept' && (target.requestId !== data.verificationId || !data.canAccept)));
  const postRow = (post: Post) => (
    <article key={post.commentId} className="ps-delivery-item">
      <div className="ps-meta">
        <strong>
          {post.authorKind === 'agent' && post.authorId ? name(post.authorId) : post.authorId || '系统'}
        </strong>
        <time>{new Date(post.createdAtUtc).toLocaleString('zh-CN')}</time>
      </div>
      {post.content && <Body text={post.content} workspaceId={studio.workspaceId} />}
      {post.fileName && <Attachment post={post} api={api} />}
    </article>
  );
  const checkRow = (row: Delivery['checks'][number], i: number) => (
    <article key={row.id + i} className="ps-delivery-item">
      <strong>{row.requirement}</strong>
      <div>
        {row.source} · {row.conclusion}
      </div>
      <Evidence refs={row.evidenceRefs} />
    </article>
  );
  return (
    <DeliverableProvider workspaceId={studio.workspaceId} key={data.verificationId || data.taskVersion}>
      {changed && (
        <Alert
          type="warning"
          message="本次交付已变化，请重新核对待处理事项。"
          action={<Button onClick={() => studio.open('tasks')}>返回待我处理</Button>}
        />
      )}
      <section aria-label="本次交付" className="ps-brief">
        <strong>
          本次交付 · {data.deliveryVersion != null ? '第 ' + data.deliveryVersion + ' 版' : '尚无核验版本'}
        </strong>
        <div>{checkProgress(data)} · 可预览不代表验收通过。</div>
        {data.gap && (
          <section className="ps-gap" aria-label="验收缺口">
            <strong>验收缺口</strong>
            <div>{data.gap}</div>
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
        <h3>已核验交付</h3>
        {verified.map(checkRow)}
        {!verified.length && <div>暂无通过检查的交付项。</div>}
        <h3>待核验候选</h3>
        {pending.map(checkRow)}
        {candidates.map(postRow)}
        {!pending.length && !candidates.length && <div>暂无待核验材料。</div>}
        <h3>普通附件</h3>
        {files.map(postRow)}
        {!files.length && <div>暂无普通附件。</div>}
        {!data.posts.length && !verified.length && (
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
