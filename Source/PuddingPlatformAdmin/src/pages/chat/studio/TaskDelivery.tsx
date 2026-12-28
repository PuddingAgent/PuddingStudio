import React from 'react';
import { Alert, Button, Modal, Spin } from 'antd';
import type { TaskDto } from '../../workspace-tasks/types';
import { DeliverableProvider } from '../documents/DeliverableProvider';
import { Attachment } from './TaskDiscussion';
import { Body } from './NodeConversation';
import { openRequest, who } from './TaskInbox';
import type { Studio } from './StudioContext';
import type { Delivery, DiscussionApi, Post } from './discussionApi';

import { beforeAcceptance, DeliveryReceipt } from '@/components/tasks/DeliveryReceipt';
import { TaskDeliverableManifestPanel } from '@/components/tasks/TaskDeliverableManifestPanel';
import { TaskAuthor } from '@/components/tasks/TaskAuthor';
import { plainText } from '@/taskPresentation';
import { checkProgress as receiptProgress, useDelivery as useSnapshot } from '@/components/tasks/useDelivery';

type RoomDelivery = Delivery & { pending?: ReturnType<typeof beforeAcceptance> };

// Keep the header, overview and delivery tab on the same version-checked phase.
export function useDelivery(api: DiscussionApi, task: TaskDto, full: boolean, revision: number): {
  delivery?: RoomDelivery; failed: boolean;
} {
  const snapshot = useSnapshot(api, task, full, revision);
  const data = snapshot.delivery;
  const pending = data && beforeAcceptance(data, task);
  return data && pending ? { ...snapshot, delivery: { ...data, gap: undefined, pending } } : snapshot;
}

export function checkProgress(data?: RoomDelivery) {
  if (!data?.isComplete) return receiptProgress(data);
  const pending = data.pending ?? beforeAcceptance(data);
  return pending ? (pending === 'running' ? '执行中' : '等待确认') : receiptProgress(data);
}

function EarlierMaterials({ children }: { children: React.ReactNode }) {
  const [expanded, setExpanded] = React.useState(false);
  return <details onToggle={e => setExpanded(e.currentTarget.open)}>
    <summary style={{ cursor: 'pointer' }}>查看已有交付材料和检查记录</summary>
    {expanded && children}
  </details>;
}

type DeliveryControls = {
  api: DiscussionApi;
  changed: (result?: TaskDto) => void;
  reload: () => void;
};

function DeliveryAction({ data, api, changed, reload }: DeliveryControls & { data: Delivery }) {
  const [state, setState] = React.useState<'idle' | 'confirm' | 'saving' | 'saved' | 'failed'>('idle');
  const assignment = data.withdrawableAssignmentId;
  const post = data.submittableDeliverableId;
  if (!assignment && !post) return null;
  const label = assignment ? '撤回未认领指派' : '提交最新交付验收';
  const confirm = async () => {
    if (state !== 'confirm') return;
    setState('saving');
    try {
      if (assignment) {
        const result = await api.withdraw(data.taskVersion, assignment);
        if (result.taskId !== data.taskId || result.version <= data.taskVersion) throw new Error();
        changed(result);
      } else if (post) {
        const result = await api.submit(data.taskVersion, post);
        if (!result.gateRunId) throw new Error();
        changed();
      }
      setState('saved');
    } catch {
      setState('failed');
    }
  };
  if (state === 'failed' || state === 'saved') return (
    <Alert type={state === 'failed' ? 'warning' : 'success'}
      message={state === 'failed' ? '未确认操作结果，任务或交付物可能已变化。' : '操作已提交，正在更新任务。'}
      action={<Button size="small" onClick={() => { setState('idle'); reload(); }}>重新核对</Button>} />
  );
  return (
    <>
      <Button type="primary" size="small" onClick={() => setState('confirm')}>{label}</Button>
      <Modal open={state !== 'idle'} title={label} okText={assignment ? '确认撤回' : '确认提交'}
        cancelText="返回" confirmLoading={state === 'saving'} onOk={confirm}
        onCancel={() => { if (state !== 'saving') setState('idle'); }}>
        {assignment
          ? '撤回后保留交付物，暂停自动派单。如果执行者已经接手，撤回会取消。'
          : '将最新一条正式交付提交验收。通过检查后才能签收。'}
        {!assignment && data.automaticChecksConfigured === false && (
          <p>本任务尚未配置自动验收规则。提交后需由工作区管理员安排独立验收。</p>
        )}
      </Modal>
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
  disabled,
  changed: onChanged,
  reload,
}: DeliveryControls & {
  studio: Studio;
  data?: RoomDelivery;
  disabled: boolean;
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
  const task = studio.view?.task ?? (page.kind === 'detail' ? page.task : undefined);
  const pending = data.pending ?? beforeAcceptance(data, task?.taskId === data.taskId ? task : undefined);
  const request = data.requests.find(r => r.kind === 'reply') ??
    data.requests.find(r => r.kind === 'start' || r.kind === 'handoff' || r.kind === 'tool');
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
  const materials = <>
    {(!pending || data.checks.length > 0) && <DeliveryReceipt data={data} name={name} />}
    <TaskDeliverableManifestPanel
      key={data.deliveryVersion ?? data.taskVersion}
      workspaceId={studio.workspaceId}
      taskId={data.taskId}
      api={api}
      renderConclusion={text => <Body text={text} workspaceId={studio.workspaceId} />}
      onOpenDirectory={folder => {
        studio.setDirectory(folder);
        studio.setFilesOpen(true);
      }}
    />
  </>;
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
        {pending ? <>
          <Alert type="info" showIcon
            message={pending === 'running' ? '任务正在执行，尚未进入最终验收。' :
              '任务正在等待人工确认，处理后会自动汇集交付材料。'}
            action={request && !disabled && data.isComplete
              ? <Button onClick={() => openRequest(studio, {
                  taskId: data.taskId, title: task?.title ?? '任务详情', version: data.taskVersion,
                }, request)}>前往确认</Button>
              : <Button onClick={execution}>查看执行记录</Button>} />
          <EarlierMaterials key={data.taskId}>{materials}</EarlierMaterials>
        </> : materials}
        {!pending && data.gap && (
          <section className="ps-gap" aria-label="验收缺口">
            <strong>验收缺口</strong>
            <div>{plainText(data.gap, '请核对本版材料和执行记录。')}</div>
            {!changed && target?.kind === 'gap' && !data.withdrawableAssignmentId && !data.submittableDeliverableId && (
              <div>
                {target.agentId
                  ? '请由 ' + who(studio, target) + ' 补交材料。'
                  : '请由工作区负责人指派执行者补交材料。'}
              </div>
            )}
            {!disabled && !changed && data.isComplete && !data.checking && !data.canAccept && (
              <DeliveryAction key={JSON.stringify([data.taskId, data.taskVersion, data.withdrawableAssignmentId, data.submittableDeliverableId])}
                api={api} data={data} changed={onChanged} reload={reload} />
            )}
            {!disabled && !changed && edit && !data.checking && (
              <Button type="link" onClick={edit}>
                补充验收标准
              </Button>
            )}
            <Button type="link" onClick={execution}>
              查看执行记录
            </Button>
          </section>
        )}
        {(!pending || candidates.length > 0) && <h3>{pending ? '已提交的材料' : '待核验候选'}</h3>}
        {candidates.map(postRow)}
        {!pending && !candidates.length && <div>暂无待核验材料。</div>}
        {(!pending || files.length > 0) && <h3>普通附件</h3>}
        {files.map(postRow)}
        {!pending && !files.length && <div>暂无普通附件。</div>}
        {!pending && !data.posts.length && !data.checks.some(c => c.passed) && (
          <Button type="link" onClick={execution}>
            暂无交付物，可前往执行记录查看进展
          </Button>
        )}
        {!pending && <Button type="link" onClick={discuss}>
          前往讨论提交材料
        </Button>}
      </section>
    </DeliverableProvider>
  );
}
