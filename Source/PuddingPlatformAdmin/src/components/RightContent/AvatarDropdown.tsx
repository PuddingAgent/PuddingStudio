import {
  LogoutOutlined,
  SettingOutlined,
  SafetyCertificateOutlined,
  UserOutlined,
} from '@ant-design/icons';
import { history, useModel } from '@umijs/max';
import { Spin } from 'antd';
import { createStyles } from 'antd-style';
import React from 'react';
import { flushSync } from 'react-dom';
import { outLogin } from '@/services/ant-design-pro/api';
import { clearRecentWorkspaceVisit } from '@/utils/workspaceNavigation';
import HeaderDropdown, { type HeaderDropdownProps } from '../HeaderDropdown';

export type GlobalHeaderRightProps = {
  menu?: boolean;
  children?: React.ReactNode;
  /** 菜单触发方式，默认 hover，Chat 用 click 避免与 Tooltip 冲突 */
  dropdownTrigger?: HeaderDropdownProps['trigger'];
  /** 菜单弹出位置，默认 bottomLeft */
  dropdownPlacement?: HeaderDropdownProps['placement'];
};

export const AvatarName = () => {
  const { initialState } = useModel('@@initialState');
  const { currentUser } = initialState || {};
  return <span className="anticon">{currentUser?.name}</span>;
};

const useStyles = createStyles(({ token }) => {
  return {
    action: {
      display: 'flex',
      height: '48px',
      marginLeft: 'auto',
      overflow: 'hidden',
      alignItems: 'center',
      padding: '0 8px',
      cursor: 'pointer',
      borderRadius: token.borderRadius,
      '&:hover': {
        backgroundColor: token.colorBgTextHover,
      },
    },
  };
});

// 顶栏菜单和对话页设置面板共用账号入口与退出流程。
export const accountItems = [
  { key: 'security', icon: <SafetyCertificateOutlined />, label: '账号安全' },
  { key: 'logout', icon: <LogoutOutlined />, label: '退出登录' },
];

export function useAccountActions() {
  /**
   * 退出登录，并且将当前的 url 保存
   */
  const loginOut = async () => {
    try {
      await outLogin();
    } catch {
      // 忽略登出接口错误，确保本地状态和跳转总是完成
    }
    localStorage.removeItem('pudding_token');
    clearRecentWorkspaceVisit();
    const { search, pathname } = window.location;
    const urlParams = new URL(window.location.href).searchParams;
    const searchParams = new URLSearchParams({
      redirect: pathname + search,
    });
    /** 此方法会跳转到 redirect 参数所在的位置 */
    const redirect = urlParams.get('redirect');
    // Note: There may be security issues, please note
    if (window.location.pathname !== '/user/login' && !redirect) {
      history.replace({
        pathname: '/user/login',
        search: searchParams.toString(),
      });
    }
  };
  const { initialState, setInitialState } = useModel('@@initialState');

  const onAction = (key: string) => {
    if (key === 'logout') {
      flushSync(() => {
        setInitialState((s) => ({ ...s, currentUser: undefined }));
      });
      loginOut();
      return;
    }
    history.push(`/account/${key}`);
  };
  return { currentUser: initialState?.currentUser, onAction };
}

export const AvatarDropdown: React.FC<GlobalHeaderRightProps> = ({
  menu,
  children,
  dropdownTrigger,
  dropdownPlacement,
}) => {
  const { styles } = useStyles();
  const { currentUser, onAction } = useAccountActions();
  const loading = (
    <span className={styles.action}>
      <Spin
        size="small"
        style={{
          marginLeft: 8,
          marginRight: 8,
        }}
      />
    </span>
  );

  if (!currentUser?.name) {
    return loading;
  }

  const menuItems = [
    ...(menu
      ? [
          {
            key: 'center',
            icon: <UserOutlined />,
            label: '个人中心',
          },
          {
            key: 'settings',
            icon: <SettingOutlined />,
            label: '个人设置',
          },
          {
            type: 'divider' as const,
          },
        ]
      : []),
    ...accountItems,
  ];

  return (
    <HeaderDropdown
      trigger={dropdownTrigger}
      placement={dropdownPlacement}
      menu={{
        selectedKeys: [],
        onClick: ({ key }) => onAction(key),
        items: menuItems,
      }}
    >
      {children}
    </HeaderDropdown>
  );
};
