import { useLayoutEffect, useRef, useState } from 'react';

// 工作台宽度会随左栏和宿主窗口变化，直接测量可分配给对话和文件预览的区域。
export function useNarrow() {
  const container = useRef<HTMLDivElement>(null);
  const [width, setWidth] = useState(() => window.innerWidth);
  useLayoutEffect(() => {
    const el = container.current!;
    const update = () => setWidth(el.clientWidth || window.innerWidth);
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
  return { container, narrow: width < 800, overlay: width < 1100 };
}
