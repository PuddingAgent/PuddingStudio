import { act, renderHook } from '@testing-library/react';
import { viewportMode } from '@/utils/viewport';
import { useViewportMode } from './useViewportMode';
import { useVisualViewport } from './useVisualViewport';

const initialWidth = window.innerWidth;
const initialViewport = Object.getOwnPropertyDescriptor(
  window,
  'visualViewport',
);

afterEach(() => {
  Object.defineProperty(window, 'innerWidth', {
    configurable: true,
    value: initialWidth,
  });
  if (initialViewport)
    Object.defineProperty(window, 'visualViewport', initialViewport);
  else Reflect.deleteProperty(window, 'visualViewport');
});

it.each([
  [375, 'mobile'],
  [767, 'mobile'],
  [768, 'tablet'],
  [1023, 'tablet'],
  [1024, 'desktop'],
] as const)('按 %ipx 判定视口', (width, mode) => {
  expect(viewportMode(width)).toBe(mode);
});

it('跨断点时更新当前模式', () => {
  const { result } = renderHook(useViewportMode);
  for (const width of [767, 768, 1024, 375]) {
    Object.defineProperty(window, 'innerWidth', {
      configurable: true,
      value: width,
    });
    act(() => {
      window.dispatchEvent(new Event('resize'));
    });
    expect(result.current).toBe(viewportMode(width));
  }
});

it('跟随可见高度与平移，不重复扣除键盘，缩放及卸载时恢复 CSS 回退', () => {
  const viewport = Object.assign(new EventTarget(), {
    height: window.innerHeight,
    scale: 1,
    offsetTop: 0,
  });
  Object.defineProperty(window, 'visualViewport', {
    configurable: true,
    value: viewport,
  });
  const { unmount } = renderHook(useVisualViewport);
  const css = (key: string) =>
    document.documentElement.style.getPropertyValue(`--pudding-${key}`);
  expect(css('keyboard-inset')).toBe('0px');
  viewport.height -= 300;
  viewport.dispatchEvent(new Event('resize'));
  expect(css('vvh')).toBe(`${viewport.height}px`);
  expect(css('keyboard-inset')).toBe('300px');
  expect(document.documentElement.hasAttribute('data-pudding-keyboard')).toBe(
    true,
  );
  viewport.offsetTop = 50;
  viewport.dispatchEvent(new Event('scroll'));
  expect(css('keyboard-inset')).toBe('250px');
  expect(css('viewport-top')).toBe('50px');
  viewport.scale = 2;
  viewport.dispatchEvent(new Event('resize'));
  expect(css('vvh')).toBe('');
  viewport.scale = 1;
  window.dispatchEvent(new Event('resize'));
  expect(css('vvh')).toBeTruthy();
  unmount();
  viewport.dispatchEvent(new Event('scroll'));
  expect(css('vvh')).toBe('');
  expect(css('keyboard-inset')).toBe('');
  expect(css('viewport-top')).toBe('');
  expect(document.documentElement.hasAttribute('data-pudding-keyboard')).toBe(
    false,
  );
});

it('布局视口同步缩小时隐藏底栏，焦点切换期间保留状态，键盘收起后恢复', () => {
  const height = window.innerHeight;
  const viewport = Object.assign(new EventTarget(), {
    height,
    scale: 1,
    offsetTop: 0,
  });
  Object.defineProperty(window, 'visualViewport', {
    configurable: true,
    value: viewport,
  });
  const input = document.body.appendChild(document.createElement('textarea'));
  const resize = (value: number) => {
    Object.defineProperty(window, 'innerHeight', { configurable: true, value });
    viewport.height = value;
    viewport.dispatchEvent(new Event('resize'));
  };
  const root = document.documentElement;
  const { unmount } = renderHook(useVisualViewport);
  try {
    input.focus();
    resize(height - 280);
    expect(root.style.getPropertyValue('--pudding-keyboard-inset')).toBe('0px');
    expect(root.hasAttribute('data-pudding-keyboard')).toBe(true);
    input.blur();
    viewport.dispatchEvent(new Event('scroll'));
    expect(root.hasAttribute('data-pudding-keyboard')).toBe(true);
    resize(height);
    expect(root.hasAttribute('data-pudding-keyboard')).toBe(false);
  } finally {
    unmount();
    resize(height);
    input.remove();
  }
});
