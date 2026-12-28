import React, { useContext, useMemo, useReducer, useState } from 'react';
import { Alert, Button, Modal, Spin, Tag } from 'antd';
import { DeliverableProvider, OpenDeliverable } from '@/pages/chat/documents/DeliverableProvider';
import { changeStats, passedTests, plainText } from '@/taskPresentation';
import { taskPosts, type Delivery } from './taskPosts';
import { checkProgress, useDelivery } from './useDelivery';
import { Attachment } from './TaskThread';

type Name = (id: string) => string;
type Preview = { title: string; text: string };

type TaskPhase = {
  status: string;
  blockerKind?: string;
  executionView?: { activeExecutions: unknown[]; hasWaitingRequest?: boolean } | null;
};

// A pending action can coexist with a running sibling. Prefer an actionable reply to a generic running banner.
export function beforeAcceptance(data: Delivery, task?: TaskPhase) {
  if (data.checking || data.canAccept || data.signature || data.requests.some(r =>
    r.kind === 'accept' || (r.kind === 'approval' && r.requestId))) return;
  if (data.requests.some(r => r.kind === 'reply') ||
    ['service_restart_recovery', 'awaitingHumanInput', 'needs_input', 'needs_user'].includes(task?.blockerKind ?? ''))
    return 'reply';
  if (data.requests.some(r => r.kind === 'start' || r.kind === 'handoff' || r.kind === 'tool') ||
    (task?.executionView?.hasWaitingRequest && task.status !== 'NeedsReview')) return 'confirm';
  if (task?.executionView?.activeExecutions.length) return 'running';
  return undefined;
}

// Mirror the signed evidence segmentation, including split surrogate pairs (TaskGateReview.Input).
function fragments(diff: string) {
  const parts: string[] = [];
  for (let start = 0; start < diff.length;) {
    let end = Math.min(start + 7200, diff.length);
    if (end < diff.length && /[\uD800-\uDBFF]/.test(diff[end - 1])) end--;
    parts.push(diff.slice(start, end));
    start = end;
  }
  return parts;
}

export function DeliveryReceipt({ data, name }: { data: Delivery; name: Name }) {
  const open = useContext(OpenDeliverable);
  const [preview, show] = useState<Preview>();
  const signed = data.signature;
  const passed = signed && passedTests(signed.reports.map(baseline => ({ baseline })));
  // Restricted receipts include totals only. Older full receipts can still derive them from the signed diff.
  const stats = signed?.addedLines != null && signed.removedLines != null
    ? { added: signed.addedLines, removed: signed.removedLines }
    : signed?.diff && changeStats(signed.diff);
  const changes = signed && signed.fileCount + ' 个文件' +
    (stats ? ' · 新增 ' + stats.added + ' 行，删除 ' + stats.removed + ' 行' : '');
  const parts = useMemo(() => fragments(signed?.diff || ''), [signed?.diff]);
  const reports = signed?.reports.map((r, i) =>
    ['第 ' + (i + 1) + ' 组 · ' + r.executed + ' 项中通过 ' + r.passed + ' 项', ...(r.tests || [])].join('\n')).join('\n\n');
  if (beforeAcceptance(data) && !data.checks.length) return null;
  const view = (label: string, text: string) =>
    <Button type="link" size="small" style={{ whiteSpace: 'normal', height: 'auto', maxWidth: '100%' }}
      onClick={() => show({ title: label, text })}>{label}</Button>;
  const evidence = (ref: string) => {
    if (ref.startsWith('file:') && open)
      return <Button type="link" size="small" style={{ whiteSpace: 'normal', height: 'auto', maxWidth: '100%' }}
        onClick={() => open({ path: ref.slice(5) })}>{ref.slice(5)}</Button>;
    if (/^https?:\/\//i.test(ref)) return <a href={ref} target="_blank" rel="noreferrer">查看报告</a>;
    if (/^gate:\/\/[^/]+\/checks$/.test(ref) && reports) return view('测试报告', reports);
    const match = /^gate:\/\/[^/]+\/diff-(\d+)$/.exec(ref);
    if (match) {
      const part = parts[Number(match[1]) - 1];
      return part ? view('变更片段 ' + match[1], part) : <span>变更详情仅管理员可见</span>;
    }
    return view('查看证据', ref);
  };
  return <section aria-label="交付验收单" style={{ display: 'grid', gap: 8, minWidth: 0, overflowWrap: 'anywhere',
    padding: 14, background: 'var(--pudding-chat-panel)', border: '1px solid var(--pudding-chat-border)', borderRadius: 12 }}>
    <div style={{ display: 'flex', flexWrap: 'wrap', alignItems: 'center', gap: 8 }}>
      <strong style={{ fontSize: 16 }}>交付验收单</strong>
      <Tag>{checkProgress(data)}</Tag>
      {data.deliveryVersion != null && <span>第 {data.deliveryVersion} 版</span>}
      {signed && <span>提交 {signed.commit.slice(0, 8)}</span>}
    </div>
    <div>
      {passed == null ? '尚无自动测试统计' : view('自动测试通过 ' + passed + ' 项', reports!)}
      {signed && changes && <> · {signed.diff
        ? view(changes, [...(signed.files || []), '', signed.diff].join('\n'))
        : changes}</>}
    </div>
    <div>独立验收 · {signed
      ? view(plainText(name(signed.reviewerAgentId), '验收智能体') + ' 已签字通过',
          [signed.reviewerAgentId, new Date(signed.signedAtUtc).toLocaleString('zh-CN'), signed.commit,
            ...data.checks.map(item => plainText(item.requirement, '验收项') + ' · ' + plainText(item.conclusion))].join('\n'))
      : '暂无签字记录'}</div>
    {data.checks.some(c => c.passed) && <strong>已核验交付</strong>}
    {data.checks.map((item, i) => <article key={item.id} style={{ borderTop: '1px solid var(--pudding-chat-border)', paddingTop: 8 }}>
      <Tag color={item.passed ? 'success' : 'warning'}>{item.passed ? '✓ 通过' : '待核实'}</Tag>
      <strong>{plainText(item.requirement, '第 ' + (i + 1) + ' 项')}</strong>
      <div>{plainText(item.source, '验收记录')} · {plainText(item.conclusion, '请核对本项证据')}</div>
      {item.evidenceRefs.length ? item.evidenceRefs.map(ref => <React.Fragment key={ref}>{evidence(ref)}</React.Fragment>)
        : <span>尚未提交本项证据</span>}
    </article>)}
    {preview && <Modal open title={preview.title} footer={null} onCancel={() => show(undefined)} width={760}>
      <pre style={{ whiteSpace: 'pre-wrap', overflowWrap: 'anywhere', maxHeight: '65vh', overflow: 'auto' }}>{preview.text}</pre>
    </Modal>}
  </section>;
}

// Both the split pane and the drawer use this version-checked read. Editable checklists never sign a delivery.
export function PinnedReceipt({ workspace, task, name }: {
  workspace: string; task: TaskPhase & { taskId: string; version: number }; name: Name;
}) {
  const api = useMemo(() => taskPosts(workspace, task.taskId), [workspace, task.taskId]);
  const [revision, retry] = useReducer(n => n + 1, 0);
  const { delivery, failed } = useDelivery(api, task, true, revision);
  if (failed) return <Alert type="warning" message="暂时无法核对交付，请刷新。"
    action={<Button onClick={retry}>重试</Button>} />;
  if (!delivery) return <Spin aria-label="正在核对交付" />;
  if (beforeAcceptance(delivery, task) || (task.status === 'InProgress' && !delivery.signature && !delivery.canAccept)) return null;
  return <DeliverableProvider workspaceId={workspace} key={delivery.verificationId || task.version}>
    <DeliveryReceipt data={delivery} name={name} />
    {delivery.gap && <div>{plainText(delivery.gap, '请核对验收材料。')}</div>}
    {delivery.posts?.filter(p => p.deliverable && p.fileName).map(p => <Attachment key={p.commentId} api={api} post={p} />)}
    <Button type="link" onClick={retry}>刷新验收单</Button>
  </DeliverableProvider>;
}
