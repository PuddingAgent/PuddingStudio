import React from 'react';
import {
  clampWidth,
  sidePanelRange,
  widthAfterDrag,
} from '../sideArtifact/sidePanelSizing';

/**
 * 左右面板共用的垂直分隔条。方向键与拖拽都按分隔条的移动方向计算。
 */
export interface SidePanelResizerProps {
  width: number;
  side?: 'left' | 'right';
  label?: string;
  range?: typeof sidePanelRange;
  className?: string;
  /** 拖动过程中持续回调（只更新内存）。 */
  onWidthChange: (width: number) => void;
  /** 拖动结束 / 键盘调整后回调（用于持久化）。 */
  onCommit?: (width: number) => void;
  /** 响应式默认宽度需要清除偏好时，由调用方接管复位。 */
  onReset?: () => void;
}

const KEYBOARD_STEP_PX = 16;

function setDragChrome(on: boolean) {
  document.body.style.userSelect = on ? 'none' : '';
  document.body.style.cursor = on ? 'col-resize' : '';
}

export const SidePanelResizer: React.FC<SidePanelResizerProps> = ({
  width,
  side = 'right',
  label = '调整文档面板宽度',
  range = sidePanelRange,
  className,
  onWidthChange,
  onCommit,
  onReset,
}) => {
  const dragging = React.useRef<{
    startX: number;
    startWidth: number;
  } | null>(null);
  const direction = side === 'left' ? -1 : 1;
  const rangeRef = React.useRef(range);
  rangeRef.current = range;

  // 最新宽度：拖动过程中父组件的 state 在变，但 window 上注册的监听是
  // **按下那一刻**的闭包。不读 ref 的话，松手时会提交拖动**开始**的宽度，
  // 拖动结果被丢掉，下次打开又变回原宽度。
  const widthRef = React.useRef(width);
  widthRef.current = width;

  // 回调也锁在 ref 里。调用方传内联箭头函数（很常见）时，`onCommit` 每次渲染
  // 都是新引用 → `stopDragging` 跟着变 → 下面那个 cleanup effect 每帧跑一次，
  // 把刚注册的 pointermove/pointerup 监听摘掉 —— 实测表现是"拖一下就停"。
  const onWidthChangeRef = React.useRef(onWidthChange);
  onWidthChangeRef.current = onWidthChange;
  const onCommitRef = React.useRef(onCommit);
  onCommitRef.current = onCommit;

  const handlePointerMove = React.useCallback(
    (e: PointerEvent) => {
      const state = dragging.current;
      if (!state) return;
      widthRef.current = widthAfterDrag(
        state.startWidth,
        direction * (e.clientX - state.startX),
        rangeRef.current,
      );
      onWidthChangeRef.current(widthRef.current);
    },
    [direction],
  );

  const stopDragging = React.useCallback(() => {
    const state = dragging.current;
    dragging.current = null;
    window.removeEventListener('pointermove', handlePointerMove);
    window.removeEventListener('pointerup', stopDragging);
    window.removeEventListener('pointercancel', stopDragging);
    window.removeEventListener('blur', stopDragging);
    setDragChrome(false);
    if (state && state.startWidth !== widthRef.current)
      onCommitRef.current?.(widthRef.current);
  }, [handlePointerMove]);

  // 组件卸载时摘掉监听，避免拖拽中途被卸载后仍然改 state。
  React.useEffect(
    () => () => {
      window.removeEventListener('pointermove', handlePointerMove);
      window.removeEventListener('pointerup', stopDragging);
      window.removeEventListener('pointercancel', stopDragging);
      window.removeEventListener('blur', stopDragging);
      if (dragging.current) setDragChrome(false);
    },
    [handlePointerMove, stopDragging],
  );

  const handlePointerDown = (e: React.PointerEvent<HTMLHRElement>) => {
    if (e.button !== 0) return;
    dragging.current = { startX: e.clientX, startWidth: width };
    // 指针捕获：文档面板里可能有 iframe（沙箱 HTML 草稿），拖到它上面时
    // 事件会被嵌套文档吞掉，表现为"拖到一半就不动了"。捕捉后事件仍回到本元素。
    try {
      e.currentTarget.setPointerCapture?.(e.pointerId);
    } catch {
      /* jsdom / 旧浏览器无此 API，忽略 */
    }
    setDragChrome(true);
    window.addEventListener('pointermove', handlePointerMove);
    window.addEventListener('pointerup', stopDragging);
    window.addEventListener('pointercancel', stopDragging);
    window.addEventListener('blur', stopDragging);
  };

  const handleKeyDown = (e: React.KeyboardEvent<HTMLHRElement>) => {
    if (e.key !== 'ArrowLeft' && e.key !== 'ArrowRight') return;
    e.preventDefault();
    const delta = e.key === 'ArrowLeft' ? -KEYBOARD_STEP_PX : KEYBOARD_STEP_PX;
    const next = widthAfterDrag(width, direction * delta, range);
    onWidthChange(next);
    onCommit?.(next);
  };

  const reset = () => {
    if (onReset) return onReset();
    onWidthChange(range.initial);
    onCommit?.(range.initial);
  };

  return (
    // biome 建议把 role="separator" 换成 <hr>：这里确实是 <hr>。
    // 分隔条是**可拖拽、可聚焦**的窗口分隔控件（带 aria-valuenow），
    // 用 <hr> 能同时满足语义与 lint，不用加 suppression。
    <hr
      aria-orientation="vertical"
      aria-label={label}
      className={className}
      title="拖动或使用左右方向键调整宽度，双击恢复默认宽度"
      aria-valuemin={range.min}
      aria-valuemax={range.max}
      aria-valuenow={clampWidth(width, range)}
      tabIndex={0}
      data-testid="side-panel-resizer"
      onPointerDown={handlePointerDown}
      onKeyDown={handleKeyDown}
      onDoubleClick={reset}
      style={{
        flex: '0 0 auto',
        width: 6,
        // <hr> 自带 margin/border，必须显式归零，否则分隔条会有 8px 上下留白。
        margin: 0,
        padding: 0,
        border: 'none',
        borderLeft: '1px solid var(--pudding-chat-border, #e5e7eb)',
        background: 'transparent',
        cursor: 'col-resize',
        // 键盘聚焦时给一条可见的焦点线，否则纯鼠标用户看不出这里能拖。
        outlineOffset: -1,
        touchAction: 'none',
      }}
    />
  );
};

export default SidePanelResizer;
