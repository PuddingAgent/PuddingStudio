import * as React from 'react';
import { fireEvent, render, screen, within } from '@testing-library/react';
import mockMenu from '@/locales/zh-CN/menu';
import { adminRoutes } from '../../../config/routes';
import { resolveAdminMenuRoutes } from './menuIcons';
import AdminFrame from './AdminFrame';

let mockPath = '/';
jest.mock('@umijs/max', () => ({
  Link: ({ to, ...props }: { to: string }) => <a href={to} {...props} />,
  useLocation: () => ({ pathname: mockPath }),
  useIntl: () => ({
    formatMessage: ({ id }: { id: string }) =>
      (mockMenu as Record<string, string>)[id],
  }),
  useModel: () => ({ initialState: { currentUser: { access: 'admin' } } }),
}));
jest.mock('@/components/GlobalActions', () => ({
  PuddingGlobalActions: ({ compact }: { compact: boolean }) => (
    <button type="button">{compact ? '紧凑操作' : '全局操作'}</button>
  ),
}));
jest.mock('@/components/ThemeMode', () => ({
  useThemeMode: () => ({ isDark: false }),
}));

const routes = resolveAdminMenuRoutes(adminRoutes);
const frame = <AdminFrame routes={routes} />;
const toggle = (name: string) => screen.getByRole('button', { name });
beforeEach(() => {
  mockPath = '/';
  jest.replaceProperty(window, 'innerWidth', 1280);
});
afterEach(() => {
  jest.restoreAllMocks();
});

test('日常工作默认展开，系统运维与诊断默认收起，两组可以独立切换', () => {
  render(frame);
  const daily = toggle('日常工作');
  const ops = toggle('系统运维与诊断');
  expect(daily.getAttribute('aria-expanded')).toBe('true');
  expect(ops.getAttribute('aria-expanded')).toBe('false');
  expect(
    screen.getByRole('link', { name: /工作区管理/ }).getAttribute('href'),
  ).toBe('/workspace');
  expect(screen.queryByText('运行节点')).toBeNull();
  fireEvent.click(daily);
  fireEvent.click(ops);
  expect(screen.queryByText('工作区管理')).toBeNull();
  expect(screen.getByText('运行节点').closest('a')?.pathname).toBe(
    '/runtime-management',
  );
  expect(screen.getByText('智能体任务图').closest('a')?.pathname).toBe(
    '/orchestration',
  );
  expect(screen.getByText('子智能体运行').closest('a')?.pathname).toBe(
    '/diagnostics/subagent-runs',
  );
  fireEvent.click(daily);
  const paths = within(screen.getByRole('navigation'))
    .getAllByRole('link')
    .map((a) => a.getAttribute('href'));
  expect(paths.sort()).toEqual(
    routes
      .filter((r) => !r.hideInMenu)
      .flatMap((r) => r.routes ?? [r])
      .filter((r) => !r.hideInMenu)
      .map((r) => r.path)
      .sort(),
  );
  fireEvent.click(ops);
  expect(screen.queryByText('运行节点')).toBeNull();
});

test('搜索跨折叠组，保留原分组关键词，清空后恢复折叠状态', () => {
  render(frame);
  const input = screen.getByLabelText('搜索管理页面');
  fireEvent.change(input, { target: { value: '系统配置' } });
  expect(screen.getByText('用户管理')).toBeTruthy();
  expect(screen.queryByRole('link', { name: /首页/ })).toBeNull();
  fireEvent.change(input, { target: { value: '无此页面' } });
  fireEvent.click(screen.getByText('清空搜索'));
  expect(screen.queryByText('用户管理')).toBeNull();
  expect(screen.getByText('首页', { selector: 'a span' })).toBeTruthy();
});

test('手机紧凑顶栏保留标题和操作，平板恢复分组名，桌面恢复侧栏', () => {
  const width = jest.replaceProperty(window, 'innerWidth', 375);
  mockPath = '/workspace/default';
  render(frame);
  const bar = within(screen.getByRole('banner'));
  expect(bar.queryByText('工作台')).toBeNull();
  expect(bar.getByText('工作区管理')).toBeTruthy();
  expect(bar.getByText('紧凑操作')).toBeTruthy();
  width.replaceValue(768);
  fireEvent(window, new Event('resize'));
  expect(bar.getByText('工作台')).toBeTruthy();
  expect(toggle('展开侧栏')).toBeTruthy();
  width.replaceValue(1024);
  fireEvent(window, new Event('resize'));
  expect(screen.getByRole('navigation')).toBeTruthy();
  expect(bar.queryByText('展开侧栏')).toBeNull();
});

test('窄屏抽屉同样支持分组展开', async () => {
  jest.replaceProperty(window, 'innerWidth', 767);
  render(frame);
  fireEvent.click(toggle('展开侧栏'));
  const ops = await screen.findByRole('button', { name: '系统运维与诊断' });
  expect(ops.getAttribute('aria-expanded')).toBe('false');
  fireEvent.click(ops);
  expect(screen.getByText('运行节点').closest('a')?.pathname).toBe(
    '/runtime-management',
  );
});

test('深链接和路由跳转会展开当前项，仍允许手动收起', () => {
  mockPath = '/diagnostics/timeline';
  const { rerender } = render(frame);
  expect(
    screen.getByRole('link', { current: 'page' }).getAttribute('href'),
  ).toBe(mockPath);
  fireEvent.click(toggle('系统运维与诊断'));
  expect(toggle('系统运维与诊断').getAttribute('aria-expanded')).toBe('false');
  mockPath = '/system-config/user-management';
  rerender(<AdminFrame routes={routes} />);
  expect(
    screen.getByRole('link', { current: 'page' }).getAttribute('href'),
  ).toBe(mockPath);
});
