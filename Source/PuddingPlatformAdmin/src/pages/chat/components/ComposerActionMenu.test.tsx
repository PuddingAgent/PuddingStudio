import { fireEvent, render, screen } from '@testing-library/react';
import * as React from 'react';
import ComposerActionMenu from './ComposerActionMenu';
import { CLI_IMAGE_UNSUPPORTED_MESSAGE } from '../utils/imageInputCapability';

jest.mock('../styles', () => {
  const styles = new Proxy(
    {},
    {
      get: (_target, prop) => String(prop),
    },
  );
  return {
    useChatStyles: () => ({ styles }),
  };
});

describe('ComposerActionMenu', () => {
  it('支持图片输入时启用图片与摄像头入口且不展示不支持提示', () => {
    const onOpenImage = jest.fn();
    const onOpenCamera = jest.fn();
    const onClose = jest.fn();

    render(
      <ComposerActionMenu
        onExport={jest.fn()}
        onClose={onClose}
        imageEnabled
        cameraEnabled
        onOpenImage={onOpenImage}
        onOpenCamera={onOpenCamera}
      />,
    );

    const imageBtn = screen.getByRole('button', { name: '上传图片视觉输入' }) as HTMLButtonElement;
    const cameraBtn = screen.getByRole('button', { name: '打开摄像头视觉输入' }) as HTMLButtonElement;
    expect(imageBtn.disabled).toBe(false);
    expect(cameraBtn.disabled).toBe(false);
    expect(screen.queryByTestId('composer-image-unsupported-hint')).toBeNull();

    fireEvent.click(imageBtn);
    expect(onOpenImage).toHaveBeenCalledTimes(1);
    expect(onClose).toHaveBeenCalledTimes(1);
  });

  it('不支持图片的 CLI 驱动禁用图片和摄像头并展示悬停与显式提示文案', () => {
    const onOpenImage = jest.fn();
    const onOpenCamera = jest.fn();

    render(
      <ComposerActionMenu
        onExport={jest.fn()}
        onClose={jest.fn()}
        imageEnabled={false}
        cameraEnabled={false}
        imageDisabledTip={CLI_IMAGE_UNSUPPORTED_MESSAGE}
        cameraDisabledTip={CLI_IMAGE_UNSUPPORTED_MESSAGE}
        imageUnsupportedHint={CLI_IMAGE_UNSUPPORTED_MESSAGE}
        onOpenImage={onOpenImage}
        onOpenCamera={onOpenCamera}
      />,
    );

    const buttons = screen.getAllByRole('button', {
      name: CLI_IMAGE_UNSUPPORTED_MESSAGE,
    }) as HTMLButtonElement[];
    expect(buttons).toHaveLength(2);
    for (const button of buttons) {
      expect(button.disabled).toBe(true);
      expect(button.getAttribute('title')).toBe(CLI_IMAGE_UNSUPPORTED_MESSAGE);
      fireEvent.click(button);
    }

    expect(onOpenImage).not.toHaveBeenCalled();
    expect(onOpenCamera).not.toHaveBeenCalled();
    expect(screen.getByTestId('composer-image-unsupported-hint').textContent).toBe(
      CLI_IMAGE_UNSUPPORTED_MESSAGE,
    );
  });
});
