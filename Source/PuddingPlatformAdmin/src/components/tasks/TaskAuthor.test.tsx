import * as React from 'react';
import { fireEvent, render, screen, within } from '@testing-library/react';
import { CopyIdentifier, taskNumberLabel } from './CopyIdentifier';
import { TaskAuthor } from './TaskAuthor';
type Post = import('./taskPosts').Post;
type WorkspaceAgentDto = import('@/services/platform/api').WorkspaceAgentDto;

jest.mock('@umijs/max', () => ({ request: jest.fn() }));

const id = 'fc26053f5d004d80b1d8f58cb5d6b970';
const post: Post = {
  commentId: 'p',
  sequence: 1,
  authorKind: 'mcp',
  authorId: 'mcp.' + id,
  content: '测试',
  createdAtUtc: '2026-12-24T23:00:00Z',
  fileSize: 0,
  deliverable: false,
};
const clipboard = Object.getOwnPropertyDescriptor(navigator, 'clipboard');
const writeText = jest.fn();
beforeEach(() => {
  writeText.mockReset().mockResolvedValue(undefined);
  Object.defineProperty(navigator, 'clipboard', {
    configurable: true,
    value: { writeText },
  });
});
afterEach(() => {
  if (clipboard) Object.defineProperty(navigator, 'clipboard', clipboard);
  else Reflect.deleteProperty(navigator, 'clipboard');
});

it('没有署名信息的附件也能查看资料', async () => {
  render(<TaskAuthor post={{ fileName: '说明.txt' } as Post} />);
  fireEvent.click(screen.getByRole('button', { name: '查看 未知身份 的资料' }));
  expect(await screen.findByText('该身份已不存在或已停用。')).toBeTruthy();
  expect(screen.queryByRole('button', { name: '复制作者 ID' })).toBeNull();
});

it('任务编号只显示和复制业务编号，失败时也仅提供业务编号', async () => {
  writeText.mockRejectedValueOnce(new Error('denied'));
  const label = taskNumberLabel({ taskId: id, displayKey: ' 473_07 ', taskNumber: 9 });
  render(<CopyIdentifier id={id} task displayLabel={label} />);
  fireEvent.click(screen.getByTitle('点击复制 #473_07'));
  expect(
    ((await screen.findByLabelText('完整编号')) as HTMLInputElement).value,
  ).toBe('#473_07');
  fireEvent.click(screen.getByText('重试复制'));
  expect(await screen.findByText('已复制')).toBeTruthy();
  expect(writeText).toHaveBeenLastCalledWith('#473_07');
});

it('无业务编号不回退到内部编号，技术信息可单独复制完整编号', async () => {
  const { container, rerender } = render(<CopyIdentifier id={id} task />);
  expect(container.textContent).toBe('');
  rerender(<CopyIdentifier id={id} task technical />);
  fireEvent.click(screen.getByText(id));
  await screen.findByText('已复制');
  expect(writeText).toHaveBeenCalledWith(id);
});

it('外部客户端显示注册名和插件头像，点头像打开资料，复制完整作者 ID', async () => {
  render(
    <TaskAuthor
      post={{
        ...post,
        author: {
          displayName: '编辑器助手',
          status: 'enabled',
          capabilities: ['hub.task.read', 'unlisted'],
        },
      }}
    />,
  );
  const trigger = screen.getByRole('button', {
    name: '查看 编辑器助手 的资料',
  });
  expect(trigger.textContent).not.toContain(post.authorId);
  fireEvent.click(trigger.querySelector('.task-author-mcp')!);
  const card = within(await screen.findByRole('region', { name: '作者资料' }));
  expect(card.getByText('外部 MCP')).toBeTruthy();
  expect(card.getByText('已启用')).toBeTruthy();
  expect(card.getByText('任务看板只读')).toBeTruthy();
  expect(card.queryByText(/unlisted/)).toBeNull();
  fireEvent.click(card.getByRole('button', { name: '复制作者 ID' }));
  expect(await card.findByText('已复制')).toBeTruthy();
  expect(writeText).toHaveBeenCalledWith(post.authorId);
});

it('点击用户姓名显示公开资料，头像失效时回退到着色首字', async () => {
  render(
    <TaskAuthor
      post={{
        ...post,
        authorKind: 'user',
        authorId: 'admin',
        author: {
          displayName: '林林',
          username: 'admin',
          role: '管理员',
          status: 'active',
          avatarUrl: '/bad.png',
        },
      }}
    />,
  );
  const face = screen.getByRole('button').querySelector('.task-author-user')!;
  fireEvent.error(face.querySelector('img')!);
  expect(face.querySelector('img')).toBeNull();
  expect(face.textContent).toBe('林');
  fireEvent.click(screen.getByText('林林'));
  expect(await screen.findByText('管理员')).toBeTruthy();
});

it('智能体使用工作区真实头像、角色、类型和即时状态', async () => {
  const agent = {
    agentId: 'a1',
    displayName: '鲸鲸',
    avatarUrl: '/whale.png',
    role: '规划',
    cliDriver: 'codex',
    isEnabled: true,
  } as WorkspaceAgentDto;
  render(
    <TaskAuthor
      post={{ ...post, authorKind: 'agent', authorId: 'a1' }}
      agents={[agent]}
      workspaceId="default"
      workingAgentIds={['a1']}
    />,
  );
  expect(
    screen
      .getByRole('button')
      .querySelector('.task-author-agent img')
      ?.getAttribute('src'),
  ).toBe('/whale.png');
  fireEvent.click(screen.getByText('鲸鲸'));
  const card = within(await screen.findByRole('region', { name: '作者资料' }));
  for (const label of ['智能体', '忙碌', '规划', 'Codex', 'default'])
    expect(card.getByText(label)).toBeTruthy();
});

it.each([
  '历史客户端',
  undefined,
])('已删除客户端使用历史名称或短编号 (%s)，资料保留全号', async (displayName) => {
  render(
    <TaskAuthor
      post={{ ...post, author: { status: 'deleted', displayName } }}
    />,
  );
  fireEvent.click(screen.getByText(displayName || 'mcp.fc2605…'));
  expect(await screen.findByText('该身份已不存在或已停用。')).toBeTruthy();
  expect(screen.getByText(post.authorId!)).toBeTruthy();
});
