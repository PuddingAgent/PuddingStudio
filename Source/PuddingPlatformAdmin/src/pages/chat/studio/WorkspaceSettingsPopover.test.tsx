import {
  fireEvent,
  render,
  screen,
  waitFor,
  within,
} from '@testing-library/react';
import { history, setLocale } from '@umijs/max';
import * as React from 'react';
import {
  THEME_MODE_STORAGE_KEY,
  ThemeProviderContainer,
} from '@/components/ThemeMode';
import { outLogin } from '@/services/ant-design-pro/api';
import { WorkspaceSettingsPopover } from './WorkspaceSettingsPopover';

const mockSetInitialState = jest.fn();
let mockAccess = 'user';
let mockLocale = 'zh-CN';

jest.mock('@umijs/max', () => ({
  history: { push: jest.fn(), replace: jest.fn() },
  getAllLocales: () => ['en-US', 'zh-CN', 'zh-TW'],
  useIntl: () => ({ locale: mockLocale }),
  setLocale: jest.fn((locale: string) => {
    mockLocale = locale;
  }),
  useModel: () => ({
    initialState: { currentUser: { name: '小林', access: mockAccess } },
    setInitialState: mockSetInitialState,
  }),
}));
jest.mock('@/services/ant-design-pro/api', () => ({ outLogin: jest.fn() }));

beforeEach(() => {
  jest.clearAllMocks();
  localStorage.removeItem(THEME_MODE_STORAGE_KEY);
  mockAccess = 'user';
  mockLocale = 'zh-CN';
});

function openSettings(workspaceId = 'team/a') {
  const view = (id: string) => (
    <ThemeProviderContainer>
      <WorkspaceSettingsPopover workspaceId={id} />
    </ThemeProviderContainer>
  );
  const { rerender } = render(view(workspaceId));
  const trigger = screen.getByRole('button', { name: '工作区设置' });
  fireEvent.click(trigger);
  const dialog = screen.getByRole('dialog', { name: '工作区设置' });
  const panel = within(dialog);
  return {
    trigger,
    dialog,
    panel,
    button: (name: string) => panel.getByRole('button', { name }),
    update: (id = workspaceId) => rerender(view(id)),
  };
}

describe('对话侧栏工作区设置', () => {
  it('普通用户可查看当前工作区设置，切换工作区后使用最新地址，不显示系统管理', () => {
    const { panel, button, update } = openSettings('old');
    expect(panel.queryByText('系统管理')).toBeNull();
    expect(panel.getByText('外观与语言')).toBeTruthy();
    expect(panel.getByText('小林')).toBeTruthy();
    expect(button('账号安全')).toBeTruthy();
    expect(button('退出登录')).toBeTruthy();
    update('team/a');
    fireEvent.click(button('当前工作区设置'));
    expect(history.push).toHaveBeenCalledWith('/workspace/team%2Fa');
  });

  it('制成品与发布始终使用最新工作区', () => {
    const { button, update } = openSettings('old');
    update('team/a');
    fireEvent.click(button('制成品与发布'));
    expect(history.push).toHaveBeenCalledWith('/workspace/team%2Fa/artifacts');
  });

  it('管理员可打开系统管理', () => {
    mockAccess = 'admin';
    const { button } = openSettings();
    fireEvent.click(button('系统管理'));
    expect(history.push).toHaveBeenCalledWith('/');
  });

  it('尚无当前工作区时可进入工作区列表', () => {
    const { button } = openSettings('');
    fireEvent.click(button('查看工作区列表'));
    expect(history.push).toHaveBeenCalledWith('/workspace');
  });

  it('显示当前主题和语言，切换后更新选中项，保持对话页打开', () => {
    const { panel, update } = openSettings();
    const theme = panel.getByRole('combobox', { name: 'Web 工作台主题' });
    const language = panel.getByRole('combobox', { name: '语言' });
    expect(panel.getByDisplayValue('跟随系统')).toBe(theme);
    expect(panel.getByDisplayValue('简体中文')).toBe(language);
    fireEvent.change(theme, { target: { value: 'dark' } });
    expect(localStorage.getItem(THEME_MODE_STORAGE_KEY)).toBe('dark');
    expect(document.documentElement.dataset.puddingTheme).toBe('dark');
    expect(panel.getByDisplayValue('深色')).toBe(theme);
    fireEvent.change(language, { target: { value: 'en-US' } });
    expect(setLocale).toHaveBeenCalledWith('en-US', false);
    update();
    expect(panel.getByDisplayValue('English')).toBe(language);
    expect(history.push).not.toHaveBeenCalled();
  });

  it('从账号组打开账号安全页', () => {
    const { button } = openSettings();
    fireEvent.click(button('账号安全'));
    expect(history.push).toHaveBeenCalledWith('/account/security');
  });

  it('退出时清除登录状态，再返回登录页', async () => {
    const { button } = openSettings();
    fireEvent.click(button('退出登录'));
    expect(outLogin).toHaveBeenCalledTimes(1);
    expect(mockSetInitialState).toHaveBeenCalledTimes(1);
    await waitFor(() =>
      expect(history.replace).toHaveBeenCalledWith(
        expect.objectContaining({ pathname: '/user/login' }),
      ),
    );
  });

  it('打开时聚焦首项，Escape 关闭并把焦点还给触发按钮', async () => {
    const { trigger, dialog, button, panel } = openSettings();
    expect(trigger.getAttribute('aria-controls')).toBe(dialog.id);
    expect(trigger.getAttribute('aria-expanded')).toBe('true');
    await waitFor(() =>
      expect(document.activeElement).toBe(button('当前工作区设置')),
    );
    const language = panel.getByRole('combobox', { name: '语言' });
    language.focus();
    fireEvent.keyDown(language, { key: 'Escape' });
    expect(trigger.getAttribute('aria-expanded')).toBe('false');
    expect(document.activeElement).toBe(trigger);
  });

  it('在收起动画结束前重新打开也能聚焦首项', async () => {
    const { trigger, button } = openSettings();
    fireEvent.keyDown(button('当前工作区设置'), { key: 'Escape' });
    fireEvent.click(trigger);
    await waitFor(() =>
      expect(document.activeElement).toBe(
        screen.getByRole('button', { name: '当前工作区设置' }),
      ),
    );
  });

  it.each([
    true,
    false,
  ])('Tab 越过弹层边界时返回触发按钮（Shift=%s）', (shiftKey) => {
    const { trigger, dialog } = openSettings();
    const controls = dialog.querySelectorAll<HTMLElement>('button, select');
    expect(
      Array.from(
        controls,
        (el) => el.getAttribute('aria-label') || el.textContent,
      ),
    ).toEqual([
      '当前工作区设置',
      '项目上下文',
      '制成品与发布',
      'Web 工作台主题',
      '语言',
      '账号安全',
      '退出登录',
    ]);
    const boundary = controls[shiftKey ? 0 : controls.length - 1];
    boundary.focus();
    fireEvent.keyDown(boundary, { key: 'Tab', shiftKey });
    expect(document.activeElement).toBe(trigger);
    expect(trigger.getAttribute('aria-expanded')).toBe('false');
  });
});
