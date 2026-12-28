import { Drawer, type DrawerProps, Modal, type ModalProps } from 'antd';
import React from 'react';
import { useViewportMode } from '@/hooks/useViewportMode';
import './ResponsiveOverlay.less';

// 保留同一个浮层实例，横竖屏切换时表单与焦点不随宽度变化重置。
export function ResponsiveDrawer(props: DrawerProps) {
  const mobile = useViewportMode() === 'mobile';
  return (
    <Drawer
      {...props}
      width={mobile ? '100vw' : props.width}
      rootClassName={mobile ? [props.rootClassName, 'pudding-mobile-drawer'].join(' ') : props.rootClassName}
    />
  );
}

export function ResponsiveModal(props: ModalProps) {
  const mobile = useViewportMode() === 'mobile';
  return (
    <Modal
      {...props}
      width={mobile ? '100vw' : props.width}
      className={mobile ? [props.className, 'pudding-mobile-modal'].join(' ') : props.className}
    />
  );
}
