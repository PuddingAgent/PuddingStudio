import type { ProLayoutProps } from '@ant-design/pro-components';

export const DARK_NAV_THEME: ProLayoutProps['navTheme'] = 'realDark';

/**
 * @name Pudding Platform 管理后台配置
 */
const Settings: ProLayoutProps & {
  pwa?: boolean;
  logo?: string;
} = {
  navTheme: 'light',
  // 管理页面与 Chat 沿用 ThemeMode 的强调色。
  layout: 'mix',
  contentWidth: 'Fluid',
  fixedHeader: true,
  fixSiderbar: true,
  colorWeak: false,
  title: 'PuddingStudio',
  pwa: false,
  logo: '/admin/assets/images/logo.png',
  iconfontUrl: '',
  token: {},
};

export default Settings;
