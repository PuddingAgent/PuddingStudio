import { Drawer, type DrawerProps, Modal, type ModalProps } from 'antd';
import React, { createContext, useContext } from 'react';
import { useViewportMode } from '@/hooks/useViewportMode';
import './ResponsiveOverlay.less';

// 子弹窗沿用祖先遮罩，Ant 负责层级递增、焦点与 Esc。上下文也能穿过 Portal。
const MaskContext = createContext(false);

function useOverlayMask(mask?: boolean) {
  const covered = useContext(MaskContext);
  const visible = !covered && mask !== false;
  return { visible, covered: covered || visible };
}

// 保留同一个浮层实例，横竖屏切换时表单与焦点不随宽度变化重置。
export function ResponsiveDrawer(props: DrawerProps) {
  const mask = useOverlayMask(props.mask);
  const mobile = useViewportMode() === 'mobile';
  return (
    <MaskContext.Provider value={mask.covered}>
      <Drawer
        {...props}
        mask={mask.visible}
        width={mobile ? '100vw' : props.width}
        rootClassName={
          mobile
            ? [props.rootClassName, 'pudding-mobile-drawer'].join(' ')
            : props.rootClassName
        }
      />
    </MaskContext.Provider>
  );
}

export function ResponsiveModal(props: ModalProps) {
  const mask = useOverlayMask(props.mask);
  const mobile = useViewportMode() === 'mobile';
  return (
    <MaskContext.Provider value={mask.covered}>
      <Modal
        {...props}
        mask={mask.visible}
        width={mobile ? '100vw' : props.width}
        className={
          mobile
            ? [props.className, 'pudding-mobile-modal'].join(' ')
            : props.className
        }
      />
    </MaskContext.Provider>
  );
}
