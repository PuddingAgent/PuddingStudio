import { useLayoutEffect } from 'react';

/** Android 可直接重排布局视口，iOS 还会平移可见视口。高度已扣除键盘，不再重复垫高。 */
export function useVisualViewport() {
  useLayoutEffect(() => {
    const viewport = window.visualViewport;
    if (!viewport) return;
    const root = document.documentElement;
    const { style } = root;
    let width = window.innerWidth;
    let restingHeight = window.innerHeight;
    const reset = () => {
      root.removeAttribute('data-pudding-keyboard');
      style.removeProperty('--pudding-vvh');
      style.removeProperty('--pudding-viewport-top');
      style.removeProperty('--pudding-keyboard-inset');
    };
    const update = () => {
      // 双指缩放交给浏览器，避免把缩放误判为键盘。
      if (viewport.scale !== 1 || viewport.height <= 0) return reset();
      // resizes-content 下两个视口会同时变短。只在尺寸改变时更新，
      // 避免从输入框点到工具按钮时因 blur 恢复底栏，导致按钮在点击中途移位。
      const editing = document.activeElement?.matches(
        'textarea, input, [contenteditable="true"]',
      );
      if (
        width !== window.innerWidth ||
        (!editing && !root.hasAttribute('data-pudding-keyboard'))
      ) {
        width = window.innerWidth;
        restingHeight = window.innerHeight;
      }
      restingHeight = Math.max(restingHeight, window.innerHeight);
      // 留出浏览器地址栏伸缩的空间。
      root.toggleAttribute(
        'data-pudding-keyboard',
        restingHeight - viewport.height > 100,
      );
      const top = Math.max(0, viewport.offsetTop);
      const inset = Math.max(0, window.innerHeight - viewport.height - top);
      style.setProperty('--pudding-vvh', `${viewport.height}px`);
      style.setProperty('--pudding-viewport-top', `${top}px`);
      style.setProperty('--pudding-keyboard-inset', `${inset}px`);
    };
    update();
    window.addEventListener('resize', update);
    viewport.addEventListener('resize', update);
    viewport.addEventListener('scroll', update);
    return () => {
      window.removeEventListener('resize', update);
      viewport.removeEventListener('resize', update);
      viewport.removeEventListener('scroll', update);
      reset();
    };
  }, []);
}
