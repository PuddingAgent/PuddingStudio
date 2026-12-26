import { adminRoutes } from '../../../config/routes';
import { resolveAdminMenuRoutes } from './menuIcons';
import { navigation } from './navigation';

const rows = (admin: boolean) =>
  navigation(resolveAdminMenuRoutes(adminRoutes), (key) => key, admin).flatMap(
    ([, entries]) => entries,
  );

test('后台导航覆盖所有可见页面，每个链接只出现一次', () => {
  const routes = resolveAdminMenuRoutes(adminRoutes);
  const listed = routes
    .filter((r) => !r.hideInMenu)
    .flatMap((r) => r.routes ?? [r])
    .filter((r) => !r.hideInMenu)
    .map((r) => r.path);
  const rendered = rows(true).map((e) => e.path);
  expect(rendered.sort()).toEqual(listed.sort());
  expect(new Set(rendered).size).toBe(rendered.length);
  expect(rendered).toContain('/auto-dream');
  expect(rendered).toContain('/memory-library');
  expect(rendered).not.toContain('/chat');
});
test('普通用户看不到整理管理入口，二级菜单的翻译路径保留', () => {
  const items = rows(false);
  expect(items.some((e) => e.path === '/auto-dream')).toBe(false);
  expect(items.some((e) => e.path === '/system-config/mobile-devices')).toBe(false);
  expect(
    items.find((e) => e.path === '/system-config/user-management')?.label,
  ).toBe('menu.systemConfig.userManagement');
});
