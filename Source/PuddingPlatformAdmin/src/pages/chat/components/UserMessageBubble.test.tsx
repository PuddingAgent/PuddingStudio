import { fireEvent, render, screen } from '@testing-library/react';
import * as React from 'react';
import { mockPrivateImages } from '../../../../tests/mockPrivateImages';
import UserMessageBubble, { singleImageFit } from './UserMessageBubble';
import { MessageTaskContext } from './MessageTaskContext';

jest.mock('../styles', () => {
  const styles = new Proxy({}, { get: (_target, prop) => String(prop) });
  return {
    useChatStyles: () => ({
      styles,
      cx: (...names: Array<string | false | undefined>) =>
        names.filter(Boolean).join(' '),
    }),
  };
});

type RenderBubbleProps = Partial<{
  content: string;
  onContextMenu: () => void;
  createdAt: number;
  status: string;
  modality: 'text' | 'voice' | 'camera' | 'image';
  visionArtifactId: string;
  visionArtifactIds: string[];
  workspaceId: string;
  userName: string;
  userAvatarUrl: string;
  metadata: Record<string, string>;
  formatTime: (ts: number) => string;
}>;

it('提问的触屏入口与右键走相同菜单', () => {
  const menu = jest.fn();
  renderBubble({ onContextMenu: menu });
  fireEvent.click(screen.getByRole('button', { name: '更多提问操作' }));
  fireEvent.contextMenu(screen.getByText('你好'));
  expect(menu).toHaveBeenCalledTimes(2);
});

const renderBubble = (props: RenderBubbleProps = {}) =>
  render(
    <UserMessageBubble
      content="你好"
      createdAt={1000}
      status="success"
      userName="我"
      formatTime={() => '10:24'}
      {...props}
    />,
  );

describe('UserMessageBubble avatar', () => {
  const defaultAvatar = '/admin/assets/images/me.png';

  it('renders the configured user avatar', () => {
    renderBubble({ userAvatarUrl: '/user-avatars/admin.png' });

    expect(screen.getByAltText('我的头像').getAttribute('src')).toBe(
      '/user-avatars/admin.png',
    );
  });

  it.each([undefined, '', '  '])('uses the default avatar for %p', (url) => {
    renderBubble({ userAvatarUrl: url });

    expect(screen.getByAltText('我的头像').getAttribute('src')).toBe(
      defaultAvatar,
    );
  });

  it('recovers from a missing upload and from a missing default image', () => {
    const { container } = renderBubble({
      userAvatarUrl: '/user-avatars/missing.png',
    });

    fireEvent.error(screen.getByAltText('我的头像'));
    expect(screen.getByAltText('我的头像').getAttribute('src')).toBe(
      defaultAvatar,
    );

    fireEvent.error(screen.getByAltText('我的头像'));
    expect(screen.queryByAltText('我的头像')).toBeNull();
    expect(
      container.querySelector('.userAvatarFallback .anticon-user'),
    ).toBeTruthy();
  });

  it('loads a newly uploaded avatar after both previous images failed', () => {
    const { rerender } = renderBubble({
      userAvatarUrl: '/user-avatars/old.png',
    });
    fireEvent.error(screen.getByAltText('我的头像'));
    fireEvent.error(screen.getByAltText('我的头像'));

    rerender(
      <UserMessageBubble
        content="你好"
        createdAt={1000}
        status="success"
        userName="我"
        userAvatarUrl="/user-avatars/new.png"
        formatTime={() => '10:24'}
      />,
    );

    expect(screen.getByAltText('我的头像').getAttribute('src')).toBe(
      '/user-avatars/new.png',
    );
  });
});

describe('UserMessageBubble voice metadata', () => {
  mockPrivateImages();
  it('marks user messages sent from voice input', () => {
    renderBubble({ modality: 'voice', content: '请总结今天的工作' });

    expect(screen.getByText('Voice')).toBeTruthy();
    expect(screen.getByText('请总结今天的工作')).toBeTruthy();
  });

  it('renders every image attached to one user message', async () => {
    renderBubble({
      content: '比较图片',
      modality: 'image',
      visionArtifactIds: ['vision-a', 'vision-b'],
      workspaceId: 'default',
    });

    expect(await screen.findByAltText('比较图片 1/2')).toBeTruthy();
    expect(screen.getByAltText('比较图片 2/2')).toBeTruthy();
  });

  it('does not replay the entrance animation for historical messages', () => {
    const { container } = renderBubble({
      content: '历史消息',
      createdAt: Date.now() - 60_000,
    });

    const bubble = container.querySelector('.userBubbleNew');
    expect(bubble).toBeTruthy();
    expect(bubble?.classList.contains('userBubbleEntrance')).toBe(false);
  });

  it('animates a message while it is being sent', () => {
    const { container } = renderBubble({
      content: '正在发送',
      createdAt: Date.now() - 60_000,
      status: 'sending',
    });

    expect(
      container.querySelector(
        '.userBubbleNew.userBubbleEntrance.userBubbleSending',
      ),
    ).toBeTruthy();
  });
});

describe('UserMessageBubble copy action (P1-4)', () => {
  it('only hands the selected message to an enabled Studio draft handler', () => {
    const draft = jest.fn();
    const { container } = render(<MessageTaskContext.Provider value={draft}>
      <UserMessageBubble content="请修复返回时跳页" createdAt={1000} status="success" formatTime={() => '10:24'} />
    </MessageTaskContext.Provider>);
    fireEvent.mouseEnter(container.firstElementChild as HTMLElement);
    fireEvent.click(screen.getByRole('button', { name: '转为任务' }));
    expect(draft).toHaveBeenCalledTimes(1);
    expect(draft).toHaveBeenCalledWith('请修复返回时跳页');
  });
  it.each(['sending', 'error'])('hides the draft action for %s messages', status => {
    const { container } = render(<MessageTaskContext.Provider value={jest.fn()}>
      <UserMessageBubble content="未发送的需求" createdAt={1000} status={status} formatTime={() => '10:24'} />
    </MessageTaskContext.Provider>);
    fireEvent.mouseEnter(container.firstElementChild as HTMLElement);
    expect(screen.queryByRole('button', { name: '转为任务' })).toBeNull();
  });
  beforeEach(() => {
    Object.defineProperty(navigator, 'clipboard', {
      configurable: true,
      value: { writeText: jest.fn().mockResolvedValue(undefined) },
    });
  });

  it('shows the copy button only after the row is hovered', () => {
    const { container } = renderBubble({ content: '复制我' });

    expect(screen.queryByRole('button', { name: '复制' })).toBeNull();

    fireEvent.mouseEnter(container.firstElementChild as HTMLElement);
    expect(screen.getByRole('button', { name: '复制' })).toBeTruthy();
    expect(screen.queryByRole('button', { name: '转为任务' })).toBeNull();
  });

  it('copies the message text and shows 1s check feedback then restores', () => {
    jest.useFakeTimers();
    try {
      const { container } = renderBubble({ content: '复制我' });
      fireEvent.mouseEnter(container.firstElementChild as HTMLElement);

      const copyButton = screen.getByRole('button', { name: '复制' });
      fireEvent.click(copyButton);

      expect(navigator.clipboard.writeText).toHaveBeenCalledWith('复制我');
      expect(screen.getByRole('button', { name: '已复制' })).toBeTruthy();

      React.act(() => {
        jest.advanceTimersByTime(1_000);
      });
      expect(screen.getByRole('button', { name: '复制' })).toBeTruthy();
      expect(screen.queryByRole('button', { name: '已复制' })).toBeNull();
    } finally {
      jest.useRealTimers();
    }
  });

  it('does not mount a copy button for empty content', () => {
    const { container } = renderBubble({ content: '' });
    fireEvent.mouseEnter(container.firstElementChild as HTMLElement);

    expect(screen.queryByRole('button', { name: '复制' })).toBeNull();
  });
});

describe('UserMessageBubble vision images (P1-5)', () => {
  const fetchImage = mockPrivateImages();

  it('renders a single image inside a 240px long-edge frame with cover top-left', async () => {
    const { container } = renderBubble({
      content: '看图',
      modality: 'image',
      visionArtifactId: 'vision-single',
      workspaceId: 'default',
    });

    // 加载完成前展示 shimmer 占位
    expect(screen.getByTestId('user-vision-loading-0')).toBeTruthy();

    const img = await screen.findByAltText('看图 1/1');
    Object.defineProperty(img, 'naturalWidth', {
      configurable: true,
      value: 800,
    });
    Object.defineProperty(img, 'naturalHeight', {
      configurable: true,
      value: 600,
    });
    fireEvent.load(img);

    // 800×600 → 长边 240，等比 240×180
    const frame = container.querySelector(
      '.userVisionImageSingle',
    ) as HTMLElement;
    expect(frame).toBeTruthy();
    expect(frame.style.width).toBe('240px');
    expect(frame.style.height).toBe('180px');
    expect(img.classList.contains('userVisionImageSingleImg')).toBe(true);
    // 加载完成后 shimmer 移除
    expect(screen.queryByTestId('user-vision-loading-0')).toBeNull();
  });

  it('clamps single-image aspect ratio to [0.25, 4] and never upscales', () => {
    // 超宽：2000×200 → 4:1 裁切盒 240×60
    expect(singleImageFit(2000, 200)).toEqual({ width: 240, height: 60 });
    // 超高：200×2000 → 1:4 裁切盒 60×240
    expect(singleImageFit(200, 2000)).toEqual({ width: 60, height: 240 });
    // 常规比例按长边 240 等比缩放
    expect(singleImageFit(1600, 1200)).toEqual({ width: 240, height: 180 });
    // 小图不放大：100×50 保持自然尺寸
    expect(singleImageFit(100, 50)).toEqual({ width: 100, height: 50 });
  });

  it('stacks multi-image attachments vertically and keeps every image clickable', async () => {
    const { container } = renderBubble({
      content: '比较图片',
      modality: 'image',
      visionArtifactIds: ['vision-a', 'vision-b', 'vision-c'],
      workspaceId: 'default',
    });

    expect(screen.getByTestId('user-vision-thumb-0')).toBeTruthy();
    expect(screen.getByTestId('user-vision-thumb-1')).toBeTruthy();
    expect(screen.getByTestId('user-vision-thumb-2')).toBeTruthy();
    expect(await screen.findAllByAltText(/比较图片 \d\/3/)).toHaveLength(3);
    // 2026-09-22：多图改上下排列（单列容器），旧的 64px tile 网格已退场
    expect(container.querySelector('.userVisionColumn')).toBeTruthy();
    expect(container.querySelector('.userVisionTileGrid')).toBeNull();
  });

  it('shares authenticated downloads across thumbnails and full-screen navigation', async () => {
    renderBubble({
      content: '比较图片',
      modality: 'image',
      visionArtifactIds: ['vision-a', 'vision-b', 'vision-c'],
      workspaceId: 'default',
    });

    expect(screen.queryByTestId('image-preview-overlay')).toBeNull();

    const thumbnails = await screen.findAllByAltText(/比较图片 \d\/3/);
    expect(fetchImage).toHaveBeenNthCalledWith(2, '/api/workspaces/default/vision-artifacts/vision-b', expect.objectContaining({
      headers: { Authorization: 'Bearer test-login' },
      mode: 'same-origin',
      redirect: 'error',
    }));
    fireEvent.click(screen.getByTestId('user-vision-thumb-1'));

    expect(
      (screen.getByTestId('image-preview-image') as HTMLImageElement).getAttribute(
        'src',
      ),
    ).toBe(thumbnails[1].getAttribute('src'));
    expect(screen.getByTestId('image-preview-counter').textContent).toContain(
      '2 / 3',
    );

    // 预览内切换不影响会话内的缩略图
    fireEvent.click(screen.getByTestId('image-preview-next'));
    expect(
      (screen.getByTestId('image-preview-image') as HTMLImageElement).getAttribute(
        'src',
      ),
    ).toBe(thumbnails[2].getAttribute('src'));
    expect(fetchImage).toHaveBeenCalledTimes(3);

    fireEvent.keyDown(document, { key: 'Escape' });
    expect(screen.queryByTestId('image-preview-overlay')).toBeNull();
  });

  it('opens the full-screen preview from a single image without multi-image navigation', async () => {
    renderBubble({
      content: '单图放大',
      modality: 'image',
      visionArtifactId: 'vision-solo',
      workspaceId: 'default',
    });

    await screen.findByAltText('单图放大 1/1');
    fireEvent.click(screen.getByTestId('user-vision-single'));

    expect(
      (screen.getByTestId('image-preview-image') as HTMLImageElement).getAttribute(
        'src',
      ),
    ).toBe('blob:test-1');
    expect(screen.queryByTestId('image-preview-next')).toBeNull();
  });

  it('does not open the preview when clicking retry on a failed image', async () => {
    renderBubble({
      content: '失败勿放大',
      modality: 'image',
      visionArtifactId: 'vision-fail-zoom',
      workspaceId: 'default',
    });

    fireEvent.error(await screen.findByAltText('失败勿放大 1/1'));
    fireEvent.click(screen.getByTestId('user-vision-retry-0'));

    // 失败占位里的重试不得冒泡成「放大预览」
    expect(screen.queryByTestId('image-preview-overlay')).toBeNull();
    await screen.findByAltText('失败勿放大 1/1');
  });

  it('retries an HTTP failure with credentials and reuses the result in preview', async () => {
    fetchImage.mockResolvedValueOnce({ ok: false, status: 401 });
    renderBubble({
      content: '看图',
      modality: 'image',
      visionArtifactId: 'vision-fail',
      workspaceId: 'default',
    });

    fireEvent.click(await screen.findByTestId('user-vision-retry-0'));
    expect(fetchImage).toHaveBeenLastCalledWith(
      expect.stringMatching(/vision-fail\?retry=\d+$/),
      expect.objectContaining({ headers: { Authorization: 'Bearer test-login' } }),
    );
    // 重试后回到加载态（shimmer 占位重新出现）
    expect(screen.getByTestId('user-vision-loading-0')).toBeTruthy();
    fireEvent.click(await screen.findByAltText('看图 1/1'));
    expect(screen.getByTestId('image-preview-image').getAttribute('src')).toBe('blob:test-1');
    expect(fetchImage).toHaveBeenCalledTimes(2);
  });

  it('keeps a failed thumbnail placeholder the same box (does not expand layout)', async () => {
    const { container } = renderBubble({
      content: '多图失败',
      modality: 'image',
      visionArtifactIds: ['vision-a', 'vision-b'],
      workspaceId: 'default',
    });

    const img0 = await screen.findByAltText('多图失败 1/2');
    const img1 = screen.getByAltText('多图失败 2/2') as HTMLImageElement;
    fireEvent.error(img0);
    fireEvent.error(img1);

    // 失败后仍是缩略图容器（不裁切、不抛大），未退化为小图标/文字行
    const thumb = container.querySelector('.userVisionThumb') as HTMLElement;
    expect(thumb).toBeTruthy();
    expect(screen.getByTestId('user-vision-retry-0')).toBeTruthy();
    expect(screen.getByTestId('user-vision-retry-1')).toBeTruthy();
  });

  it('keeps a failed single placeholder at the 240px box size', async () => {
    const { container } = renderBubble({
      content: '单图失败',
      modality: 'image',
      visionArtifactId: 'vision-single-fail',
      workspaceId: 'default',
    });

    const img = await screen.findByAltText('单图失败 1/1');
    fireEvent.error(img);

    const frame = container.querySelector(
      '.userVisionImageSingle',
    ) as HTMLElement;
    expect(frame).toBeTruthy();
    // 尺寸类断言：保持单图 240px 占位容器（CSS 默认 240×240，未注入内联尺寸）
    expect(frame.style.width).toBe('');
    expect(screen.getByTestId('user-vision-retry-0')).toBeTruthy();
  });
});

describe('UserMessageBubble error state (P1-4)', () => {
  it('renders red failure text with metadata.error as title detail', () => {
    renderBubble({
      status: 'error',
      metadata: { error: '连接超时，请重试' },
    });

    const errorText = screen.getByText('发送失败');
    expect(errorText).toBeTruthy();
    expect(errorText.getAttribute('title')).toBe('连接超时，请重试');
  });

  it('falls back to a generic title when metadata has no error field', () => {
    renderBubble({ status: 'error' });

    const errorText = screen.getByText('发送失败');
    expect(errorText.getAttribute('title')).toBe('消息发送失败，请稍后重试');
  });

  it('does not render failure text while sending or after success', () => {
    const { rerender } = renderBubble({ status: 'sending' });
    expect(screen.queryByText('发送失败')).toBeNull();

    rerender(
      <UserMessageBubble
        content="你好"
        createdAt={1000}
        status="success"
        userName="我"
        formatTime={() => '10:24'}
      />,
    );
    expect(screen.queryByText('发送失败')).toBeNull();
  });
});
