import { EditorView } from '@codemirror/view';
import {
  act,
  fireEvent,
  render,
  screen,
  waitFor,
  within,
} from '@testing-library/react';
import { request } from '@umijs/max';
import * as React from 'react';
import { mockPrivateImages } from '../../../tests/mockPrivateImages';
import { PuddingMarkdownEditor } from './PuddingMarkdownEditor';

jest.mock('@umijs/max', () => ({ request: jest.fn() }));

const post = request as jest.Mock;
const shot = (name = '截图.png') =>
  new File(['png'], name, { type: 'image/png' });
const result = (n: string) => ({ artifactId: 'vision-' + n.repeat(32) });
const send = jest.fn();
const pending = jest.fn();
const file = jest.fn();

function Harness({
  value = '',
  ...options
}: Partial<import('./editorTypes').PuddingMarkdownEditorProps>) {
  const [text, setText] = React.useState(value);
  return (
    <PuddingMarkdownEditor
      workspaceId="demo"
      value={text}
      onChange={setText}
      onPendingUploadsChange={pending}
      onSubmitShortcut={send}
      onFileAttachment={file}
      {...options}
    />
  );
}

function mount(options = {}) {
  const ui = render(<Harness {...options} />);
  const field = screen.getByRole('textbox', { name: 'Markdown 正文' });
  const view = EditorView.findFromDOM(field)!;
  return {
    ...ui,
    field,
    view,
    text: () => view.state.doc.toString(),
    paste: (...files: File[]) =>
      fireEvent.paste(field, { clipboardData: { files } }),
    type: (text: string) =>
      act(() => view.dispatch(view.state.replaceSelection(text))),
  };
}

describe('Markdown 编辑器', () => {
  mockPrivateImages();
  beforeEach(() => {
    jest.clearAllMocks();
    post.mockReset();
  });

  it('粘贴后继续输入，多图逆序完成只改各自占位并保持光标', async () => {
    let finish!: (value: ReturnType<typeof result>) => void;
    post
      .mockReturnValueOnce(
        new Promise((resolve) => {
          finish = resolve;
        }),
      )
      .mockResolvedValueOnce(result('b'));
    const { field, view, text, paste, type } = mount({ value: '前后' });
    act(() => view.dispatch({ selection: { anchor: 1 } }));
    paste(shot('a.png'), shot('b.png'));
    expect(text()).toMatch(/^前\n\n!\[上传中\.\.\.\]\(uploading:\/\//);
    expect(pending).toHaveBeenLastCalledWith(2);
    expect(screen.getByAltText('a.png').getAttribute('src')).toBe(
      'blob:test-1',
    );
    type('继续');
    fireEvent.keyDown(field, { key: 'Enter', ctrlKey: true });
    expect(send).not.toHaveBeenCalled();
    await waitFor(() => expect(text()).toContain(result('b').artifactId));
    expect(text()).toContain('上传中');
    expect(pending).toHaveBeenLastCalledWith(1);
    await act(async () => finish(result('a')));
    const link = (n: string) =>
      '![图片](/api/workspaces/demo/vision-artifacts/' +
      result(n).artifactId +
      ')';
    expect(text()).toBe('前\n\n' + link('a') + ' ' + link('b') + '\n\n继续后');
    expect(view.state.selection.main.head).toBe(text().length - 1);
    expect(pending).toHaveBeenLastCalledWith(0);
    expect(URL.revokeObjectURL).toHaveBeenCalledWith('blob:test-1');
    fireEvent.keyDown(field, { key: 'Enter', ctrlKey: true });
    expect(send).toHaveBeenCalledTimes(1);
  });

  it('拖放附件与图片分流，单张失败可在预览重试，移除另一张后不再回填', async () => {
    let finish!: (value: ReturnType<typeof result>) => void;
    post
      .mockRejectedValueOnce(new Error())
      .mockReturnValueOnce(
        new Promise((resolve) => {
          finish = resolve;
        }),
      )
      .mockResolvedValueOnce(result('a'));
    const { field, view, text } = mount({ value: '甲乙' });
    const doc = new File(['pdf'], 'a.pdf', { type: 'application/pdf' });
    jest.spyOn(view, 'posAtCoords').mockReturnValue(1);
    const dataTransfer = {
      types: ['Files'],
      files: [shot(), doc, shot('b.png')],
      items: [shot()],
    };
    fireEvent.dragOver(field, { dataTransfer });
    expect(screen.getByText('松开以插入正文图片')).toBeTruthy();
    fireEvent.drop(field, { dataTransfer });
    expect(screen.queryByText('松开以插入正文图片')).toBeNull();
    expect(file).toHaveBeenCalledWith(doc);
    expect(text()).toMatch(/^甲\n/);
    const preview = within(screen.getByRole('region'));
    fireEvent.click(await preview.findByText('重试'));
    await waitFor(() => expect(text()).toContain(result('a').artifactId));
    await waitFor(() =>
      expect(preview.getAllByText('移除占位')).toHaveLength(1),
    );
    fireEvent.click(preview.getByText('移除占位'));
    await act(async () => finish(result('b')));
    expect(text()).not.toContain(result('b').artifactId);
    expect(text()).not.toContain('uploading:');
    expect(pending).toHaveBeenLastCalledWith(0);
  });

  it('选图遵守数量、格式与字数限制，卸载时清理本地图片', () => {
    post.mockReturnValue(new Promise(() => {}));
    const { container, unmount, paste, text } = mount({ variant: 'compact' });
    paste(shot(), shot(), shot(), shot(), shot());
    expect(screen.getByText(/每次可插入/)).toBeTruthy();
    paste(new File(['<svg>'], 'photo.svg', { type: 'image/svg+xml' }));
    expect(post).not.toHaveBeenCalled();
    const picker = container.querySelector('input[type=file]')!;
    fireEvent.change(picker, { target: { files: [shot()] } });
    expect(text()).toContain('uploading://');
    unmount();
    expect(URL.revokeObjectURL).toHaveBeenCalledWith('blob:test-1');
    expect(pending).toHaveBeenLastCalledWith(0);
    const short = mount({ maxLength: 5 });
    short.paste(shot());
    expect(short.text()).toBe('');
    expect(post).toHaveBeenCalledTimes(1);
  });

  it('三态与专注模式保留同一份草稿，工具栏编辑支持字数上限', () => {
    const { container, text, type, view } = mount({ maxLength: 8 });
    fireEvent.click(screen.getByTitle('粗体 (Ctrl+B)'));
    type('你好');
    expect(text()).toBe('**你好**');
    expect(within(screen.getByRole('region')).getByText('你好').tagName).toBe(
      'STRONG',
    );
    fireEvent.click(screen.getByText('预览'));
    expect(screen.queryByRole('textbox')).toBeNull();
    fireEvent.click(screen.getByText('编辑'));
    expect(screen.queryByRole('region')).toBeNull();
    fireEvent.click(screen.getByTitle('展开大编辑器'));
    expect(container.querySelector('[data-full=true]')).toBeTruthy();
    fireEvent.click(screen.getByText('分栏'));
    expect(EditorView.findFromDOM(screen.getByRole('textbox'))).toBe(view);
    type('超过限制');
    expect(text()).toBe('**你好**');
    expect(screen.getByText(/字数达到上限/)).toBeTruthy();
  });

  it('分栏双向同步，按两侧可滚动距离计算比例', () => {
    const { view } = mount({ value: '正文' });
    const preview = screen.getByRole('region');
    Object.defineProperties(view.scrollDOM, {
      scrollHeight: { value: 1100 },
      clientHeight: { value: 100 },
    });
    Object.defineProperties(preview, {
      scrollHeight: { value: 600 },
      clientHeight: { value: 100 },
    });
    view.scrollDOM.scrollTop = 500;
    fireEvent.scroll(view.scrollDOM);
    expect(preview.scrollTop).toBe(250);
    preview.scrollTop = 100;
    fireEvent.scroll(preview);
    expect(view.scrollDOM.scrollTop).toBe(200);
  });
});
