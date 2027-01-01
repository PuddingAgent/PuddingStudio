import { fireEvent, render, screen } from '@testing-library/react';
import * as React from 'react';
import { mockPrivateImages } from '../../../tests/mockPrivateImages';
import { RichMarkdown } from './RichMarkdown';

jest.mock('./UploadFeedback', () => ({
  UploadThumbnail: ({ src }: { src: string }) => src,
}));

describe('共享 Markdown 渲染', () => {
  const fetchImage = mockPrivateImages();
  const image = (name: string) =>
    `![${name}](/api/workspaces/demo/vision-artifacts/${name})`;

  it('支持 GFM、公式和实际的代码着色，代码内不加工表情', () => {
    const content = [
      '😀 $x^2$',
      '',
      '- [x] 完成',
      '',
      '```js',
      'const smile = "😀";',
      '```',
    ].join('\n');
    const { container } = render(<RichMarkdown content={content} />);
    expect(container.querySelector('.katex')).toBeTruthy();
    expect(
      container.querySelector('input[type="checkbox"]:checked'),
    ).toBeTruthy();
    expect(container.querySelector('code .token.keyword')?.textContent).toBe(
      'const',
    );
    expect(container.querySelectorAll('[data-md-emoji]')).toHaveLength(1);
    expect(container.querySelector('pre pre')).toBeNull();
    expect(container.querySelector('[data-code-copy]')).toBeTruthy();
  });

  it('仅对图片开放严格的临时地址，阻止外链、跨区图和自定义协议链接', () => {
    const content = [
      '![临时](uploading://tmp-1)',
      '![错误](uploading://tmp-1/other)',
      '[链接](uploading://tmp-1)',
      '![跨区](/api/workspaces/other/vision-artifacts/x)',
      '![外链](https://example.org/remote.png)',
    ].join('\n');
    const { container } = render(
      <RichMarkdown workspaceId="demo" content={content} />,
    );
    expect(container.textContent?.match(/uploading:\/\//g)).toHaveLength(1);
    expect(container.textContent).toContain('uploading://tmp-1');
    expect(container.querySelector('a')?.getAttribute('href') || '').toBe('');
    expect(container.querySelector('img')).toBeNull();
    expect(fetchImage).not.toHaveBeenCalled();
  });

  it('相邻图片跨空行组成网格，保留正文边界和图片鉴权', async () => {
    const content = [
      image('a'),
      image('b') + ' ' + image('c'),
      '说明',
      image('d'),
    ].join('\n\n');
    const { container } = render(
      <RichMarkdown workspaceId="demo" content={content} />,
    );
    await screen.findByAltText('d');
    const gallery = container.querySelector('.pudding-picture-grid');
    expect(gallery?.querySelectorAll('.task-picture img')).toHaveLength(3);
    expect(gallery?.contains(screen.getByText('说明'))).toBe(false);
    expect(gallery?.contains(screen.getByAltText('d'))).toBe(false);
    expect(fetchImage).toHaveBeenCalledTimes(4);
    const second = screen.getByAltText('b');
    fireEvent.click(second);
    const download = await screen.findByRole('link', { name: '下载原图' });
    expect(download.getAttribute('href')).toBe(second.getAttribute('src'));
    expect(download.getAttribute('download')).toBeTruthy();
    expect(
      document.querySelector('.ant-image-preview-switch-right'),
    ).toBeTruthy();
    expect(document.querySelector('.anticon-zoom-in')).toBeTruthy();
  });

  it('第一张图后上传完成时，灯箱仍按正文顺序切图和下载', async () => {
    const { rerender } = render(
      <RichMarkdown
        workspaceId="demo"
        content={`![临时](uploading://tmp-1) ${image('b')}`}
      />,
    );
    const second = await screen.findByAltText('b');
    rerender(
      <RichMarkdown workspaceId="demo" content={`${image('a')} ${image('b')}`} />,
    );
    const first = await screen.findByAltText('a');
    fireEvent.click(first);
    const download = await screen.findByRole('link', { name: '下载原图' });
    expect(download.getAttribute('href')).toBe(first.getAttribute('src'));
    fireEvent.click(document.querySelector('.ant-image-preview-switch-right')!);
    expect(download.getAttribute('href')).toBe(second.getAttribute('src'));
  });

  it('默认不启用聊天专属围栏，宿主可选择注入渲染', () => {
    const content = '```panel\n{}\n```';
    const { container, rerender } = render(<RichMarkdown content={content} />);
    expect(container.querySelector('code.language-panel')?.textContent).toBe(
      '{}',
    );
    rerender(
      <RichMarkdown
        content={content}
        extraRichBlocks={(name, code) => (
          <strong>
            {name} · {code}
          </strong>
        )}
      />,
    );
    expect(screen.getByText('panel · {}')).toBeTruthy();
  });
});
