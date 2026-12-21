import { act, fireEvent, render, screen, waitFor } from '@testing-library/react';
import * as React from 'react';
import {
  deleteWorkspaceAgentAvatar,
  getWorkspaceAgent,
  listAgentAvatars,
  setWorkspaceAgentAvatar,
  updateWorkspaceAgent,
  uploadWorkspaceAgentAvatar,
} from '@/services/platform/api';
import AgentAvatarPicker from './AgentAvatarPicker';
import AgentProfilePopover from './AgentProfilePopover';
import AgentQuickEditDrawer from './AgentQuickEditDrawer';

jest.mock('@umijs/max', () => ({ useModel: () => ({ initialState: {} }) }));
jest.mock('@/services/platform/api', () => ({
  deleteWorkspaceAgentAvatar: jest.fn(),
  getWorkspaceAgent: jest.fn(),
  listAgentAvatars: jest.fn(),
  listAgentCliModels: jest.fn(() => Promise.resolve({})),
  setWorkspaceAgentAvatar: jest.fn(),
  updateWorkspaceAgent: jest.fn(),
  uploadWorkspaceAgentAvatar: jest.fn(),
}));
jest.mock('@/hooks/useChatModelCatalog', () => ({
  useChatModelCatalog: () => ({ groups: [], loading: false }),
}));
jest.mock('../hooks/useChatState', () => ({
  getAgentName: (value: { name: string }) => value.name,
}));

const agent = {
  agentId: 'a1',
  name: '小助手',
  isEnabled: true,
  avatarId: 'neutral',
  avatarUrl: '/agent-avatar-neutral.png',
  cliDriver: 'codex',
  cliInstallationId: 'desk',
} as import('@/services/platform/api').WorkspaceAgentDto;
const items = [
  ['neutral', '默认'],
  ['bot-qwen', '豆豆眼 · Qwen'],
  ['bot-deepseek', '豆豆眼 · DeepSeek'],
  ['model-deepseek-flash', 'DeepSeek Flash'],
  ['cli-codex', 'Codex CLI'],
  ['style-panda', '水墨 · 熊猫'],
  ['mint', '经典薄荷'],
].map(([avatarId, name], sortOrder) => ({
  avatarId,
  name,
  url: '/' + avatarId + '.png',
  isEnabled: true,
  sortOrder,
}));
const props = {
  agent,
  workspaceId: 'default',
  onClose: jest.fn(),
  onUpdated: jest.fn(),
};
const button = (name: string | RegExp) => screen.getByRole('button', { name });
const click = (name: string | RegExp) => fireEvent.click(button(name));

beforeEach(() => {
  jest.clearAllMocks();
  (listAgentAvatars as jest.Mock).mockResolvedValue([
    ...items,
    { ...items[1], name: '已停用', isEnabled: false },
  ]);
  (getWorkspaceAgent as jest.Mock).mockResolvedValue(agent);
  (setWorkspaceAgentAvatar as jest.Mock).mockResolvedValue({
    avatarId: 'bot-qwen',
    avatarUrl: '/bot-qwen.png',
  });
});

test('资料卡按需打开，选择预设只改头像，弹窗点击不会选中会话', async () => {
  const parent = jest.fn();
  render(
    <div onClick={parent}>
      <AgentProfilePopover
        agent={agent}
        workspaceId="default"
        statusLabel="空闲"
        statusTone="idle"
        open
        onChat={jest.fn()}
        onEdit={jest.fn()}
        onAgentUpdated={props.onUpdated}
      >
        <span>智能体</span>
      </AgentProfilePopover>
    </div>,
  );
  expect(listAgentAvatars).not.toHaveBeenCalled();
  await act(async () => { click('更换头像'); });
  fireEvent.click(await screen.findByRole('button', { name: '豆豆眼 · Qwen' }));
  expect(screen.queryByText('已停用')).toBeNull();
  expect(setWorkspaceAgentAvatar).not.toHaveBeenCalled();
  expect(button('豆豆眼 · Qwen').getAttribute('aria-pressed')).toBe('true');
  click('保存头像');
  await waitFor(() =>
    expect(props.onUpdated).toHaveBeenCalledWith({
      ...agent,
      avatarId: 'bot-qwen',
      avatarUrl: '/bot-qwen.png',
    }),
  );
  expect(setWorkspaceAgentAvatar).toHaveBeenCalledWith(
    'default',
    'a1',
    'bot-qwen',
  );
  expect(updateWorkspaceAgent).not.toHaveBeenCalled();
  expect(parent).not.toHaveBeenCalled();
});

test('分类切换和全库搜索支持多种形象，取消不保存', async () => {
  render(<AgentAvatarPicker {...props} />);
  await screen.findByText('Qwen');
  for (const [category, item] of [
    [/命\s*令行/, 'Codex CLI'],
    [/风\s*格/, '水墨 · 熊猫'],
    [/经\s*典/, '经典薄荷'],
  ] as const) {
    click(category);
    click(item);
  }
  expect(screen.queryByRole('button', { name: '默认' })).toBeNull();
  const search = screen.getByPlaceholderText(/搜索全部头像/);
  fireEvent.change(search, { target: { value: 'deepseek' } });
  click('豆豆眼 · DeepSeek');
  click('DeepSeek Flash');
  fireEvent.change(search, { target: { value: '找不到' } });
  click('浏览头像');
  click(/取\s*消/);
  expect(props.onClose).toHaveBeenCalledTimes(1);
  expect(setWorkspaceAgentAvatar).not.toHaveBeenCalled();
});

test('目录失败可重试，预设保存失败保留选择，能改回默认头像', async () => {
  (listAgentAvatars as jest.Mock).mockRejectedValueOnce(new Error('offline'));
  (setWorkspaceAgentAvatar as jest.Mock).mockRejectedValueOnce(
    new Error('offline'),
  );
  (deleteWorkspaceAgentAvatar as jest.Mock).mockResolvedValue(agent);
  render(
    <AgentAvatarPicker
      {...props}
      agent={{
        ...agent,
        avatarId: 'bot-deepseek',
        avatarUrl: '/bot-deepseek.png',
      }}
    />,
  );
  fireEvent.click(await screen.findByText('重新加载'));
  await screen.findByText('Qwen');
  click('豆豆眼 · Qwen');
  click('保存头像');
  await screen.findByText(/头像保存失败/);
  expect(props.onClose).not.toHaveBeenCalled();
  click('恢复默认');
  expect(deleteWorkspaceAgentAvatar).not.toHaveBeenCalled();
  click('保存头像');
  await waitFor(() => expect(props.onUpdated).toHaveBeenCalledWith(agent));
  expect(deleteWorkspaceAgentAvatar).toHaveBeenCalledWith('default', 'a1');
});

test('上传先校验和预览，提交后释放本地预览', async () => {
  URL.createObjectURL = jest.fn(() => 'blob:preview');
  URL.revokeObjectURL = jest.fn();
  (uploadWorkspaceAgentAvatar as jest.Mock).mockResolvedValue({
    avatarUrl: '/custom',
  });
  const { unmount } = render(<AgentAvatarPicker {...props} />);
  await screen.findByText('Qwen');
  const input = document.querySelector(
    'input[type="file"]',
  ) as HTMLInputElement;
  fireEvent.change(input, {
    target: { files: [new File(['test'], 'bad.gif', { type: 'image/gif' })] },
  });
  await screen.findByText(/请选择不超过/);
  const file = new File(['image'], 'avatar.png', { type: 'image/png' });
  fireEvent.change(input, { target: { files: [file] } });
  expect(screen.getByText('avatar.png')).toBeTruthy();
  expect(uploadWorkspaceAgentAvatar).not.toHaveBeenCalled();
  click('保存头像');
  await waitFor(() => expect(props.onUpdated).toHaveBeenCalled());
  expect(uploadWorkspaceAgentAvatar).toHaveBeenCalledWith(
    'default',
    'a1',
    file,
  );
  unmount();
  expect(URL.revokeObjectURL).toHaveBeenCalledWith('blob:preview');
});

test('修改配置时另存头像保留名称草稿，不触发配置保存', async () => {
  render(<AgentQuickEditDrawer {...props} />);
  const input = await screen.findByDisplayValue('小助手');
  fireEvent.change(input, { target: { value: '编辑中的名称' } });
  click('更换头像');
  await screen.findByText('Qwen');
  click('豆豆眼 · Qwen');
  click('保存头像');
  await waitFor(() => expect(props.onUpdated).toHaveBeenCalled());
  expect(screen.getByDisplayValue('编辑中的名称')).toBeTruthy();
  expect(updateWorkspaceAgent).not.toHaveBeenCalled();
  expect(props.onClose).not.toHaveBeenCalled();
});
