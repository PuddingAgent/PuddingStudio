import { useLayoutEffect, useRef, useState } from 'react';
import { MOBILE_BREAKPOINT } from '@/utils/viewport';

// 用展开时的默认栏宽判断断点。拖动本身不能触发浮层模式，否则手柄会在松手前卸载。
export function useNarrow(sidebarOpen?: boolean) {
  const container = useRef<HTMLDivElement>(null);
  const [width, setWidth] = useState(() => window.innerWidth);
  useLayoutEffect(() => {
    const el = container.current;
    if (!el) return;
    const update = () =>
      setWidth(
        Math.floor(
          el.getBoundingClientRect().width ||
            el.clientWidth ||
            window.innerWidth,
        ),
      );
    update();
    const observer =
      typeof ResizeObserver === 'undefined'
        ? undefined
        : new ResizeObserver(update);
    observer?.observe(el);
    window.addEventListener('resize', update);
    return () => {
      observer?.disconnect();
      window.removeEventListener('resize', update);
    };
  }, []);
  // 与 studioSurface.less 的默认导航宽度、workspace.less 的收起宽度和页边距一致。
  const initial = Math.round(Math.min(295, Math.max(245, width * 0.1895)));
  const mobile = width < MOBILE_BREAKPOINT;
  const rail = mobile || sidebarOpen == null ? 0 : sidebarOpen ? initial : 58;
  const available = width - (mobile ? 0 : 8);
  const body = available - rail;
  return {
    container,
    narrow: body < 800,
    overlay: body < 1100,
    available,
    rail,
  };
}
