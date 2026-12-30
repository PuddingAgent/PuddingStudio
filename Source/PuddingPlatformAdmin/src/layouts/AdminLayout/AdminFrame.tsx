import {
  DownOutlined,
  MenuFoldOutlined,
  MenuUnfoldOutlined,
  MessageOutlined,
  SearchOutlined,
} from '@ant-design/icons';
import { Link, useIntl, useLocation, useModel } from '@umijs/max';
import {
  Button,
  ConfigProvider,
  Drawer,
  Input,
  type ThemeConfig,
} from 'antd';
import * as React from 'react';
import { PuddingGlobalActions } from '@/components/GlobalActions';
import { buttonTokens, dark as night, light } from '@/components/ThemeMode/tokens';
import { useThemeMode } from '@/components/ThemeMode';
import { useViewportMode } from '@/hooks/useViewportMode';
import { StudioMark } from './StudioMark';
import type { AdminMenuRouteConfig } from './menuIcons';
import './studioAdmin.less';

import { daily, navigation, operations } from './navigation';

function studioTheme(dark: boolean): ThemeConfig {
  const palette = dark ? night : light;
  const { surface, text, secondary } = palette;
  const muted = dark ? '#2d2e31' : '#f6f6f5';
  const line = dark ? '#38393d' : '#e4e4e3';
  return {
    token: {
      colorPrimary: palette.action,
      colorBgLayout: dark ? '#161719' : '#f3f3f1',
      colorBgContainer: surface,
      colorBgElevated: surface,
      colorText: text,
      colorTextHeading: text,
      colorTextSecondary: secondary,
      colorBorderSecondary: line,
      colorBorder: dark ? '#505157' : '#d6d6d4',
      colorFillAlter: muted,
      borderRadius: 9,
      borderRadiusLG: 13,
      controlHeight: 36,
      fontFamily:
        '-apple-system,BlinkMacSystemFont,"Segoe UI","Microsoft YaHei UI",sans-serif',
    },
    components: {
      Table: {
        headerBg: muted,
        headerColor: secondary,
        borderColor: line,
        rowHoverBg: muted,
        cellPaddingBlock: 13,
      },
      Card: { headerHeight: 50, headerFontSize: 15, bodyPadding: 20 },
      Button: { ...buttonTokens(palette), defaultShadow: 'none', primaryShadow: 'none', fontWeight: 500 },
      Select: {
        optionSelectedColor: text,
        optionSelectedBg: dark ? '#3a4353' : '#eaf0ff',
        optionActiveBg: muted,
      },
      Tabs: { titleFontSize: 14, horizontalItemGutter: 24 },
      Drawer: { paddingLG: 22 },
      Modal: { contentBg: surface },
    },
  };
}

export default function AdminFrame({
  routes,
  children,
}: React.PropsWithChildren<{ routes: AdminMenuRouteConfig[] }>) {
  const { pathname } = useLocation();
  const { formatMessage } = useIntl();
  const { initialState } = useModel('@@initialState');
  const { isDark } = useThemeMode();
  const admin = initialState?.currentUser?.access === 'admin';
  const config = React.useMemo(() => studioTheme(isDark), [isDark]);
  const sections = React.useMemo(
    () =>
      navigation(
        routes,
        (id) =>
          formatMessage({
            id,
            defaultMessage: id.endsWith('subagentDelegation')
              ? '子智能体委派'
              : id.split('.').pop(),
          }),
        admin,
      ),
    [routes, formatMessage, admin],
  );
  const [expanded, setExpanded] = React.useState({ [daily]: true, [operations]: false });
  const [filter, setFilter] = React.useState('');
  const [collapsed, setCollapsed] = React.useState(false);
  const [mobileOpen, setMobileOpen] = React.useState(false);
  const viewport = useViewportMode();
  const narrow = viewport !== 'desktop';
  React.useEffect(() => {
    if (!narrow) setMobileOpen(false);
  }, [narrow]);
  const nav = React.useRef<HTMLElement>(null);
  const content = React.useRef<HTMLDivElement>(null);
  const current = sections
    .flatMap(([, items]) => items)
    .find(
      (item) =>
        item.path === pathname ||
        (item.path === '/workspace' && pathname.startsWith('/workspace/')),
    );
  React.useEffect(() => {
    if (current?.section) {
      const section = current.section;
      setExpanded((open) => open[section] ? open : { ...open, [section]: true });
    }
    setMobileOpen(false);
    setFilter('');
    if (content.current) content.current.scrollTop = 0;
  }, [pathname, current?.section]);
  React.useEffect(() => {
    if (!filter) nav.current?.querySelector('[aria-current="page"]')?.scrollIntoView?.({ block: 'nearest' });
  }, [current, collapsed, mobileOpen, narrow, filter, expanded]);
  const query = filter.trim().toLocaleLowerCase();
  const matches = sections
    .map(([group, items]) => ({
      group,
      items: items.filter((item) =>
        (group + ' ' + item.group + ' ' + item.label)
          .toLocaleLowerCase()
          .includes(query),
      ),
    }))
    .filter((s) => s.items.length);
  const sidebar = (
    <div className="pa-rail">
      <div className="pa-brand">
        <Link to="/">
          <StudioMark />
          PuddingStudio
        </Link>
        <Button
          type="text"
          aria-label="收起侧栏"
          icon={<MenuFoldOutlined />}
          onClick={() => (narrow ? setMobileOpen(false) : setCollapsed(true))}
        />
      </div>
      <Link className="pa-chat" to="/chat">
        <MessageOutlined />
        返回对话
      </Link>
      <Input
        className="pa-search"
        aria-label="搜索管理页面"
        prefix={<SearchOutlined />}
        allowClear
        placeholder="搜索管理页面"
        value={filter}
        onChange={(e) => setFilter(e.target.value)}
      />
      <nav ref={nav} aria-label="管理导航">
        {matches.map(({ group, items }) => {
          const open = !!query || expanded[group];
          return (
            <section key={group}>
              <h2>
                <button
                  className="pa-section-toggle"
                  type="button"
                  aria-expanded={open}
                  disabled={!!query}
                  onClick={() => setExpanded((prev) => ({ ...prev, [group]: !prev[group] }))}
                >
                  {group}
                  <DownOutlined aria-hidden rotate={open ? 0 : -90} />
                </button>
              </h2>
              {open && items.map((item, index) => (
                <React.Fragment key={item.path}>
                  {group === operations && item.group !== items[index - 1]?.group && (
                    <h3>{item.group}</h3>
                  )}
                  <Link
                    to={item.path}
                    title={item.label}
                    onClick={() => setMobileOpen(false)}
                    aria-current={item === current ? 'page' : undefined}
                  >
                    {item.icon}
                    <span>{item.label}</span>
                  </Link>
                </React.Fragment>
              ))}
            </section>
          );
        })}
        {!matches.length && (
          <div className="pa-no-match">
            没有匹配的管理页
            <Button type="link" onClick={() => setFilter('')}>
              清空搜索
            </Button>
          </div>
        )}
      </nav>
    </div>
  );
  return (
    <ConfigProvider
      theme={config}
      modal={{ className: 'pa-modal' }}
      drawer={{ className: 'pa-drawer' }}
    >
      <div className="pa-studio">
        {narrow ? (
          <Drawer
            placement="left"
            width="min(310px, 90vw)"
            closable={false}
            open={mobileOpen}
            onClose={() => setMobileOpen(false)}
            rootClassName="pa-navigation"
            styles={{ body: { padding: 0 } }}
          >
            {sidebar}
          </Drawer>
        ) : (
          !collapsed && sidebar
        )}
        <div className="pa-window">
          <header className="pa-bar">
            {(narrow || collapsed) && (
              <Button
                type="text"
                aria-label="展开侧栏"
                icon={<MenuUnfoldOutlined />}
                onClick={() =>
                  narrow ? setMobileOpen(true) : setCollapsed(false)
                }
              />
            )}
            <div className="pa-location">
              {current && viewport !== 'mobile' && <span>{current.group}</span>}
              <strong>{current?.label ?? '后台管理'}</strong>
            </div>
            <PuddingGlobalActions variant="chat" compact />
          </header>
          <div ref={content} className="pa-content">
            {children}
          </div>
        </div>
      </div>
    </ConfigProvider>
  );
}
