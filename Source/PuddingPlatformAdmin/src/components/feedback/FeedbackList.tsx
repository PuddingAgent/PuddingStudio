import { Alert, Button, Divider, Form, Input, List, Space, Tag, Typography } from 'antd';
import React, { useMemo, useState } from 'react';
import { EmptyState, ErrorAlert, Skeleton } from '@/components/FeedbackStates';
import { ResponsiveDrawer } from '@/components/ResponsiveOverlay';
import type { TaskDto } from '@/contracts/tasks';
import { canDevelop, canReview, type WorkspaceRole } from '@/contracts/workspaceRole';
import { TASK_STATUS_LABELS } from '@/services/platform/taskStatus';
import { needsReview, needsTriage } from '../tasks/feedbackQueues';
import { taskTitleWithNumber } from '../tasks/taskNumber';
import { taskPosts } from '../tasks/taskPosts';
import { Attachment, usePosts } from '../tasks/TaskThread';
import DecisionModal, { type Decision, decisionLabels } from './DecisionModal';
import { useScreenshotPicker } from './FeedbackFields';

interface Props {
  workspaceId: string;
  workspaceRole: WorkspaceRole;
  mode: 'issues' | 'review' | 'triage';
  tasks: TaskDto[];
  onRefresh: () => void;
}

function taskStatus(task: TaskDto) {
  switch (task.triageState) {
    case 'pending_triage': return '待分诊';
    case 'need_info': return '待补充信息';
    case 'rejected': return '暂不处理';
    default:
      if (task.convertedToTaskId) return '已立项';
      return task.status === 'NeedsReview' ? '待复测' : TASK_STATUS_LABELS[task.status];
  }
}

function decisions(workspaceRole: WorkspaceRole, task: TaskDto): Decision[] {
  if (needsTriage(task)) {
    return canDevelop(workspaceRole) ? ['accept', 'need_info', 'reject'] : [];
  }
  if (canReview(workspaceRole) && needsReview(task)) {
    return ['passed', 'rejected'];
  }
  return [];
}

function Discussion({ workspaceId, task, workspaceRole }: Pick<Props, 'workspaceId' | 'workspaceRole'> & { task: TaskDto }) {
  const api = useMemo(() => taskPosts(workspaceId, task.taskId), [workspaceId, task.taskId]);
  const thread = usePosts(api, true);
  const [form] = Form.useForm<{ content: string }>();
  const [busy, setBusy] = useState(false);
  const [failed, setFailed] = useState(false);
  const { file, clear, onPaste, field } = useScreenshotPicker(busy);
  async function reply({ content }: { content?: string }) {
    if (busy || (!file && !content?.trim())) return;
    setBusy(true);
    try {
      thread.append(await api.publish({ content, file }));
      form.resetFields();
      clear();
      setFailed(false);
    } catch {
      setFailed(true);
    } finally {
      setBusy(false);
    }
  }
  return (
    <>
      <Divider>讨论与补充</Divider>
      {thread.error && <ErrorAlert retry={thread.refresh}>暂时无法加载讨论，请检查网络。</ErrorAlert>}
      {thread.busy && <Skeleton label="正在加载讨论" rows={2} />}
      {thread.more}
      {thread.posts.map(post => (
        <div key={post.commentId} style={{ marginBottom: 16 }}>
          <Typography.Text type="secondary">
            {post.author?.displayName || '项目成员'} · {new Date(post.createdAtUtc).toLocaleString()}
          </Typography.Text>
          <div style={{ whiteSpace: 'pre-wrap' }}>{post.content}</div>
          {post.fileName && <Attachment api={api} post={post} />}
        </div>
      ))}
      {workspaceRole !== 'viewer' && (
        <Form form={form} onFinish={reply} disabled={busy} onPaste={onPaste}>
          <Form.Item name="content" rules={file ? [] : [{ required: true, whitespace: true, message: '请填写补充信息或添加截图' }]}>
            <Input.TextArea rows={3} placeholder="补充问题细节或回复追问" />
          </Form.Item>
          <Space wrap>
            {field}
            <Button type="primary" htmlType="submit" loading={busy}>发送补充信息</Button>
          </Space>
          {failed && <Alert type="error" message="发送失败，请检查网络后重新发送。" />}
        </Form>
      )}
    </>
  );
}

export default function FeedbackList({ workspaceId, workspaceRole, mode, tasks, onRefresh }: Props) {
  const [detail, setDetail] = useState<TaskDto>();
  const [active, setActive] = useState<{ task: TaskDto; decision: Decision }>();
  if ((mode === 'review' && !canReview(workspaceRole)) || (mode === 'triage' && !canDevelop(workspaceRole))) return null;
  const decide = (task: TaskDto) => decisions(workspaceRole, task).map(decision => (
    <Button
      key={decision}
      type={decision === 'accept' || decision === 'passed' ? 'primary' : 'default'}
      danger={decision === 'reject' || decision === 'rejected'}
      onClick={() => setActive({ task, decision })}
    >
      {decisionLabels[decision]}
    </Button>
  ));
  const dialog = active && decisions(workspaceRole, active.task).includes(active.decision) && (
    <DecisionModal
      {...active} workspaceId={workspaceId} onClose={() => setActive(undefined)}
      onSuccess={() => {
        setActive(undefined);
        setDetail(undefined);
        onRefresh();
      }}
    />
  );
  const empty = { issues: '还没有问题反馈', review: '暂无需要复测的单据', triage: '暂无待分诊的反馈' };
  return (
    <>
      <List
        dataSource={tasks}
        rowKey="taskId"
        pagination={tasks.length > 20 ? { pageSize: 20, showSizeChanger: false } : false}
        locale={{ emptyText: <EmptyState action={<Button onClick={onRefresh}>刷新列表</Button>}>{empty[mode]}</EmptyState> }}
        renderItem={task => (
          <List.Item style={{ gap: 12, flexWrap: 'wrap' }}>
            <div style={{ flex: '1 1 250px', minWidth: 0 }}>
              <Typography.Text strong style={{ overflowWrap: 'anywhere' }}>{taskTitleWithNumber(task)}</Typography.Text>
              <div style={{ marginTop: 6 }}>
                <Tag color={task.triageState === 'need_info' ? 'orange' : 'blue'}>{taskStatus(task)}</Tag>
                <Typography.Text type="secondary">{new Date(task.updatedAtUtc).toLocaleString()}</Typography.Text>
              </div>
            </div>
            <Space wrap>
              <Button onClick={() => setDetail(task)}>查看详情</Button>
              {decide(task)}
            </Space>
          </List.Item>
        )}
      />
      {detail ? (
        <ResponsiveDrawer open title={taskTitleWithNumber(detail)} width={540} onClose={() => setDetail(undefined)}>
          <div style={{ overflowWrap: 'anywhere' }}>
            <Space wrap>
              <Tag color="blue">{taskStatus(detail)}</Tag>
              {decide(detail)}
            </Space>
            <p style={{ whiteSpace: 'pre-wrap', marginTop: 16 }}>{detail.description}</p>
            <Discussion key={detail.taskId} workspaceId={workspaceId} workspaceRole={workspaceRole} task={detail} />
          </div>
          {dialog}
        </ResponsiveDrawer>
      ) : dialog}
    </>
  );
}
