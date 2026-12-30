import { fireEvent, render, screen } from '@testing-library/react';
import React from 'react';
import { mockPrivateImages } from '../../../../tests/mockPrivateImages';
import MarkdownBlock from './MarkdownBlock';

// 与聊天叶子组件的测试环境一致：样式键即类名（见 messageStyleContext 的 testStyles）。
const styles = new Proxy<Record<string, string>>(
  {},
  {
    get: (_target, property) => String(property),
  },
);

const WORKSPACE_ID = 'default';
const ARTIFACT_ID = `vision-${'a'.repeat(32)}`;
const ARTIFACT_SRC = `/api/workspaces/${WORKSPACE_ID}/vision-artifacts/${ARTIFACT_ID}`;

const renderBlock = (markdownText: string) =>
  render(
    <MarkdownBlock
      markdownText={markdownText}
      styles={styles}
      workspaceId={WORKSPACE_ID}
    />,
  );

describe('MarkdownBlock 制品图（language-image）', () => {
  const fetchImage = mockPrivateImages();
  it('任务图只从当前工作区鉴权加载，阻止匿名外链和跨区图片', async () => {
    const other = ARTIFACT_SRC.replace('default', 'other');
    const markdownText = '![结果](' + ARTIFACT_SRC + ') ![跨区](' + other + ') ![外链](https://example.org/a.png)';
    render(<MarkdownBlock taskImages markdownText={markdownText} styles={styles} workspaceId={WORKSPACE_ID} />);
    expect((await screen.findByAltText('结果')).getAttribute('src')).toBe('blob:test-1');
    expect(fetchImage).toHaveBeenCalledTimes(1);
    expect(screen.queryByAltText('跨区')).toBeNull();
    expect(screen.queryByAltText('外链')).toBeNull();
  });

  it('renders the artifact image from the vision artifact id', async () => {
    renderBlock(['```image', ARTIFACT_ID, '```'].join('\n'));

    const image = await screen.findByAltText('智能体生成的图片');
    expect(fetchImage).toHaveBeenCalledWith(
      ARTIFACT_SRC,
      expect.objectContaining({
        headers: { Authorization: 'Bearer test-login' },
      }),
    );
    expect(image.getAttribute('src')).toBe('blob:test-1');
    expect(image.getAttribute('loading')).toBe('lazy');
  });

  it('opens the full-screen preview when clicking the artifact image', async () => {
    renderBlock(['```image', ARTIFACT_ID, '```'].join('\n'));

    // 没有可点击的包裹层时，这条断言会失败 —— 反向锁住「制品图必须可放大」。
    expect(screen.queryByTestId('image-preview-overlay')).toBeNull();

    fireEvent.click(await screen.findByTestId('zoomable-image'));

    expect(screen.getByTestId('image-preview-overlay')).toBeTruthy();
    expect(
      (
        screen.getByTestId('image-preview-image') as HTMLImageElement
      ).getAttribute('src'),
    ).toBe('blob:test-1');
    expect(fetchImage).toHaveBeenCalledTimes(1);

    fireEvent.keyDown(document, { key: 'Escape' });
    expect(screen.queryByTestId('image-preview-overlay')).toBeNull();
  });

  it('keeps the caller wrapper class so existing artifact styling is preserved', async () => {
    renderBlock(['```image', ARTIFACT_ID, '```'].join('\n'));

    const trigger = await screen.findByTestId('zoomable-image');
    expect(trigger.className).toContain('artifactImageWrap');
    expect(
      (screen.getByAltText('智能体生成的图片') as HTMLImageElement).className,
    ).toContain('artifactImage');
  });

  it('does not render an image when the vision artifact id is malformed', () => {
    renderBlock(['```image', 'not-a-vision-id', '```'].join('\n'));

    expect(screen.queryByAltText('智能体生成的图片')).toBeNull();
    expect(screen.queryByTestId('zoomable-image')).toBeNull();
  });

  it.each([
    'gif',
    'bmp',
  ])('renders a supported %s artifact path', async (ext) => {
    renderBlock(['```image', `images/${ARTIFACT_ID}.${ext}`, '```'].join('\n'));
    const image = await screen.findByAltText('智能体生成的图片');
    expect(image.getAttribute('src')).toBe('blob:test-1');
  });

  it('shares one image for relative and absolute links in the current workspace', async () => {
    renderBlock(
      `![截图](${ARTIFACT_SRC}) ![预览](${location.origin}${ARTIFACT_SRC})`,
    );
    expect((await screen.findByAltText('截图')).getAttribute('src')).toBe(
      'blob:test-1',
    );
    expect(screen.getByAltText('预览').getAttribute('src')).toBe('blob:test-1');
    expect(fetchImage).toHaveBeenCalledTimes(1);
  });

  it.each([
    'https://external.example' + ARTIFACT_SRC,
    '//external.example' + ARTIFACT_SRC,
    ARTIFACT_SRC.replace('/default/', '/other/'),
    ARTIFACT_SRC + '/more',
    '/assets/example.png',
  ])('never attaches a token to %s', (src) => {
    renderBlock(`![插图](${src})`);
    expect(screen.getByAltText('插图').getAttribute('src')).toBe(src);
    expect(fetchImage).not.toHaveBeenCalled();
  });
});
