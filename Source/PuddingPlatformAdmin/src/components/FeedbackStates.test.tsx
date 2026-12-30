import { contrast } from '../../tests/contrast';
import { fireEvent, render, screen } from '@testing-library/react';
import React from 'react';
import { EmptyState, ErrorAlert, Skeleton } from './FeedbackStates';
import { ResponsiveDrawer, ResponsiveModal } from './ResponsiveOverlay';
import { buttonTokens, dark, light } from './ThemeMode/tokens';

function check(fg: string, bg: string) {
  expect(contrast(fg, bg)).toBeGreaterThanOrEqual(4.5);
}

it.each([
  light,
  dark,
])('正文和主按钮在 $canvas 上的对比度不低于 4.5', (palette) => {
  const button = buttonTokens(palette);
  check(palette.action, palette.actionSoft);
  for (const bg of [palette.canvas, palette.surface, palette.subtle]) {
    for (const text of [
      palette.text,
      palette.secondary,
      palette.tertiary,
      button.defaultHoverColor,
      button.defaultActiveColor,
      button.colorError,
      button.colorErrorHover,
      button.colorErrorActive,
      button.colorLink,
      button.colorLinkHover,
      button.colorLinkActive,
    ])
      check(text, bg);
  }
  for (const bg of [
    button.colorPrimary,
    button.colorPrimaryHover,
    button.colorPrimaryActive,
  ])
    check(button.primaryColor, bg);
  for (const bg of [
    button.colorError,
    button.colorErrorHover,
    button.colorErrorActive,
  ])
    check(button.dangerColor, bg);
});

it('加载、正常空集和读取失败分别呈现，各操作只在对应状态触发', () => {
  const next = jest.fn();
  const retry = jest.fn();
  const { rerender } = render(<Skeleton label="正在读取任务" />);
  expect(screen.getByRole('status', { name: '正在读取任务' })).toBeTruthy();
  rerender(
    <EmptyState
      action={
        <button onClick={next} type="button">
          新建
        </button>
      }
    >
      还没有任务
    </EmptyState>,
  );
  expect(screen.queryByRole('alert')).toBeNull();
  fireEvent.click(screen.getByRole('button'));
  expect(next).toHaveBeenCalledTimes(1);
  rerender(<ErrorAlert retry={retry}>任务加载失败</ErrorAlert>);
  expect(screen.getByRole('alert').textContent).toContain('任务加载失败');
  fireEvent.click(screen.getByRole('button'));
  expect(retry).toHaveBeenCalledTimes(1);
});

it.each([true, false])('抽屉与子弹窗只保留一层遮罩（外层 mask=%s）', (mask) => {
  render(
    <ResponsiveDrawer open mask={mask} title="编辑">
      <ResponsiveModal open title="确认" />
    </ResponsiveDrawer>,
  );
  expect(document.querySelectorAll('.ant-drawer-mask')).toHaveLength(
    Number(mask),
  );
  expect(document.querySelectorAll('.ant-modal-mask')).toHaveLength(
    Number(!mask),
  );
});
