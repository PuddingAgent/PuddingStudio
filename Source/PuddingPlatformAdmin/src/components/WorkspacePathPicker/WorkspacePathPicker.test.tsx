import { act, fireEvent, render, screen, waitFor } from '@testing-library/react';
import { Button, Form } from 'antd';
import * as React from 'react';
import { FOLDER_PICKER_ACK_TIMEOUT_MS } from '@/pages/chat/integration/folderPicker';
import { browseDirectories, validateDirectory } from '@/services/platform/api';
import { PATH_VALIDATE_DEBOUNCE_MS, WorkspacePathFormItems, WorkspacePathPicker } from './index';
import {
  buildCreateProjectBasePathPayload,
  buildEditProjectBasePathPayload,
  extractApiErrorMessage,
  interpretValidation,
  resolveEditProjectBasePath,
} from './pathValidation';

jest.mock('@/services/platform/api', () => ({
  browseDirectories: jest.fn(),
  validateDirectory: jest.fn(),
}));

const mockValidate = validateDirectory as jest.Mock;
const mockBrowse = browseDirectories as jest.Mock;

const okResponse = {
  isValid: true,
  normalizedPath: 'D:\\Projects\\demo',
  exists: true,
  created: false,
  canCreate: false,
  isGitRepo: true,
  isWritable: true,
  errorCode: null,
  message: null,
  boundWorkspaceIds: [],
};

const flushValidation = async () => {
  await act(async () => {
    await new Promise((resolve) => setTimeout(resolve, PATH_VALIDATE_DEBOUNCE_MS + 50));
  });
};

beforeEach(() => {
  mockValidate.mockReset();
  mockBrowse.mockReset();
});

describe('pathValidation 纯逻辑', () => {
  it('interpretValidation 区分 valid / will-create / needs-create / invalid', () => {
    expect(interpretValidation(okResponse, false).status).toBe('valid');
    const missing = { ...okResponse, isValid: false, exists: false, canCreate: true };
    expect(interpretValidation(missing, false).status).toBe('needs-create');
    expect(interpretValidation(missing, true).status).toBe('will-create');
    const bad = { ...okResponse, isValid: false, exists: false, canCreate: false, message: '禁止绑定系统目录' };
    expect(interpretValidation(bad, true)).toMatchObject({ status: 'invalid', message: '禁止绑定系统目录' });
  });

  it('编辑回填：未触碰回填当前值，显式清空发送 null，修改取 trim 值（防覆盖清空）', () => {
    expect(resolveEditProjectBasePath(undefined, 'D:\\Projects\\demo')).toBe('D:\\Projects\\demo');
    expect(resolveEditProjectBasePath(undefined, null)).toBeNull();
    expect(resolveEditProjectBasePath('', 'D:\\Projects\\demo')).toBeNull();
    expect(resolveEditProjectBasePath('   ', 'D:\\Projects\\demo')).toBeNull();
    expect(resolveEditProjectBasePath('  E:\\new  ', 'D:\\Projects\\demo')).toBe('E:\\new');
    expect(buildEditProjectBasePathPayload({}, 'D:\\Projects\\demo')).toEqual({
      projectBasePath: 'D:\\Projects\\demo',
      createDirectoryIfMissing: false,
    });
    expect(buildEditProjectBasePathPayload({ projectBasePath: '', createDirectoryIfMissing: true }, 'D:\\x')).toEqual({
      projectBasePath: null,
      createDirectoryIfMissing: false,
    });
  });

  it('创建载荷：留空不带字段，填写才带 projectBasePath 与 createDirectoryIfMissing', () => {
    expect(buildCreateProjectBasePathPayload({ projectBasePath: '  ', createDirectoryIfMissing: true })).toEqual({});
    expect(buildCreateProjectBasePathPayload({})).toEqual({});
    expect(buildCreateProjectBasePathPayload({ projectBasePath: ' D:\\a ', createDirectoryIfMissing: true })).toEqual({
      projectBasePath: 'D:\\a',
      createDirectoryIfMissing: true,
    });
  });

  it('extractApiErrorMessage 优先服务端 message，否则回退', () => {
    expect(extractApiErrorMessage({ response: { data: { message: '路径在黑名单' } } }, '失败')).toBe('路径在黑名单');
    expect(extractApiErrorMessage(new Error('Request failed with status code 400'), '失败')).toBe('失败');
    expect(extractApiErrorMessage(undefined, '失败')).toBe('失败');
  });
});

describe('<WorkspacePathPicker /> 即时校验', () => {
  function Controlled({ initial = '', createIfMissing }: { initial?: string; createIfMissing?: boolean }) {
    const [value, setValue] = React.useState(initial);
    return <WorkspacePathPicker value={value} onChange={setValue} createIfMissing={createIfMissing} />;
  }

  it('输入后防抖校验，且永不带 createDirectoryIfMissing=true', async () => {
    mockValidate.mockResolvedValue(okResponse);
    render(<Controlled />);
    fireEvent.change(screen.getByLabelText('项目基路径'), { target: { value: 'D:\\Projects\\demo' } });
    expect(mockValidate).not.toHaveBeenCalled();
    await flushValidation();
    expect(mockValidate).toHaveBeenCalledTimes(1);
    expect(mockValidate.mock.calls[0][0]).toEqual({
      path: 'D:\\Projects\\demo',
      createDirectoryIfMissing: false,
      excludeWorkspaceId: null,
    });
    expect(await screen.findByText('目录可用（Git 仓库）')).toBeTruthy();
  });

  it('目录不存在：未勾选提示需要自动创建；勾选后提示保存时创建', async () => {
    mockValidate.mockResolvedValue({ ...okResponse, isValid: false, exists: false, canCreate: true });
    const { rerender } = render(<WorkspacePathPicker value="D:\\new" createIfMissing={false} />);
    await flushValidation();
    expect(await screen.findByText(/请勾选「目录不存在时自动创建」/)).toBeTruthy();
    rerender(<WorkspacePathPicker value="D:\\new" createIfMissing />);
    await flushValidation();
    expect(await screen.findByText('目录不存在，保存时将自动创建')).toBeTruthy();
    for (const [req] of mockValidate.mock.calls) {
      expect(req.createDirectoryIfMissing).toBe(false);
    }
  });

  it('服务端判定非法时展示后端 message', async () => {
    mockValidate.mockResolvedValue({
      ...okResponse,
      isValid: false,
      exists: true,
      canCreate: false,
      message: '禁止绑定系统目录',
    });
    render(<Controlled initial="C:\\Windows" />);
    await flushValidation();
    expect(await screen.findByText('禁止绑定系统目录')).toBeTruthy();
  });

  it('校验接口不可用（非管理员 403 / 网络错误）→ 降级提示，文本输入仍可用', async () => {
    mockValidate.mockRejectedValue(new Error('403'));
    render(<Controlled />);
    const input = screen.getByLabelText('项目基路径') as HTMLInputElement;
    fireEvent.change(input, { target: { value: 'D:\\Projects\\demo' } });
    await flushValidation();
    expect(await screen.findByText(/暂时无法在线校验/)).toBeTruthy();
    expect(input.disabled).toBe(false);
    expect(input.value).toBe('D:\\Projects\\demo');
  });

  it('留空不调用校验接口，提示使用系统默认目录', async () => {
    render(<Controlled />);
    await flushValidation();
    expect(mockValidate).not.toHaveBeenCalled();
    expect(screen.getByText('留空则使用系统默认工作区目录')).toBeTruthy();
  });
});

describe('<WorkspacePathPicker /> 桌面原生浏览', () => {
  const originalChrome = Object.getOwnPropertyDescriptor(window, 'chrome');
  let webview: EventTarget & { postMessage: jest.Mock };
  const browse = () => screen.getByRole('button', { name: /浏览/ }) as HTMLButtonElement;

  beforeEach(() => {
    webview = Object.assign(new EventTarget(), { postMessage: jest.fn() });
    Object.defineProperty(window, 'chrome', { configurable: true, value: { webview } });
  });
  afterEach(() => {
    if (originalChrome) Object.defineProperty(window, 'chrome', originalChrome);
    else Reflect.deleteProperty(window, 'chrome');
  });

  async function respond(status: 'picked' | 'cancelled' | 'error') {
    const [{ requestId }] = webview.postMessage.mock.calls[0];
    expect(requestId).toMatch(/^[A-Za-z0-9._:-]{1,64}$/);
    await act(async () => {
      webview.dispatchEvent(new MessageEvent('message', {
        data: { type: 'pudding.folderPicker.result', requestId, status, path: 'D:\\Projects\\demo' },
      }));
    });
  }

  it('优先弹原生选择器，等待时防重入，回填后走原有校验', async () => {
    mockValidate.mockResolvedValue(okResponse);
    function Controlled() {
      const [value, setValue] = React.useState('');
      return <WorkspacePathPicker value={value} onChange={setValue} excludeWorkspaceId="demo" />;
    }
    render(<Controlled />);
    fireEvent.click(browse());
    expect(browse().disabled).toBe(true);
    fireEvent.click(browse());
    expect(webview.postMessage).toHaveBeenCalledTimes(1);
    await respond('picked');
    expect((screen.getByLabelText('项目基路径') as HTMLInputElement).value).toBe('D:\\Projects\\demo');
    expect(mockBrowse).not.toHaveBeenCalled();
    await flushValidation();
    expect(mockValidate.mock.calls[0][0]).toEqual({
      path: 'D:\\Projects\\demo', createDirectoryIfMissing: false, excludeWorkspaceId: 'demo',
    });
  });

  it('取消保留原值，不打开第二个选择器', async () => {
    const onChange = jest.fn();
    render(<WorkspacePathPicker value="D:\old" onChange={onChange} />);
    fireEvent.click(browse());
    await respond('cancelled');
    expect(onChange).not.toHaveBeenCalled();
    expect(mockBrowse).not.toHaveBeenCalled();
    expect(browse().disabled).toBe(false);
  });

  it('原生错误时从当前路径打开服务端浏览', async () => {
    mockBrowse.mockResolvedValue({ currentPath: 'D:\\old', shortcuts: [], directories: [] });
    render(<WorkspacePathPicker value="D:\old" />);
    fireEvent.click(browse());
    await respond('error');
    expect(mockBrowse).toHaveBeenCalledWith('D:\\old');
    expect(await screen.findByText('选择项目基路径')).toBeTruthy();
  });

  it('旧外壳不确认时只回落一次，迟到的选择不会回填', async () => {
    jest.useFakeTimers();
    try {
      const onChange = jest.fn();
      mockBrowse.mockResolvedValue({ currentPath: null, shortcuts: [], directories: [] });
      render(<WorkspacePathPicker value="" onChange={onChange} />);
      fireEvent.click(browse());
      expect(mockBrowse).not.toHaveBeenCalled();
      await act(async () => { jest.advanceTimersByTime(FOLDER_PICKER_ACK_TIMEOUT_MS); });
      expect(mockBrowse).toHaveBeenCalledTimes(1);
      await respond('picked');
      expect(onChange).not.toHaveBeenCalled();
    } finally {
      jest.useRealTimers();
    }
  });

  it('切换工作区时解除监听，迟到结果不写入新工作区', async () => {
    const remove = jest.spyOn(webview, 'removeEventListener');
    const onChange = jest.fn();
    const { rerender } = render(<WorkspacePathPicker value="" excludeWorkspaceId="a" onChange={onChange} />);
    fireEvent.click(browse());
    rerender(<WorkspacePathPicker value="" excludeWorkspaceId="b" onChange={onChange} />);
    expect(remove).toHaveBeenCalledTimes(1);
    await respond('picked');
    expect(onChange).not.toHaveBeenCalled();
    expect(mockBrowse).not.toHaveBeenCalled();
  });
});

describe('<WorkspacePathPicker /> 目录浏览', () => {
  const root = {
    currentPath: null,
    parentPath: null,
    shortcuts: [{ name: 'D:\\ (Data)', fullPath: 'D:\\', kind: 'drive' }],
    directories: [],
  };
  const projects = {
    currentPath: 'D:\\Projects',
    parentPath: 'D:\\',
    shortcuts: root.shortcuts,
    directories: [
      { name: 'demo', fullPath: 'D:\\Projects\\demo', isGitRepo: true, hasChildren: false },
    ],
  };

  it('逐级浏览并选择目录后回填路径', async () => {
    mockValidate.mockResolvedValue(okResponse);
    mockBrowse.mockImplementation(async (path?: string | null) => {
      if (path === 'D:\\Projects\\demo') return { ...projects, currentPath: path, parentPath: 'D:\\Projects', directories: [] };
      if (path === 'D:\\') return projects;
      return root;
    });
    const onChange = jest.fn();
    render(<WorkspacePathPicker value="" onChange={onChange} />);
    fireEvent.click(screen.getByRole('button', { name: /浏览/ }));
    fireEvent.click(await screen.findByRole('button', { name: 'D:\\ (Data)' }));
    fireEvent.click(await screen.findByRole('button', { name: /demo/ }));
    await waitFor(() => expect(mockBrowse).toHaveBeenLastCalledWith('D:\\Projects\\demo'));
    const ok = await screen.findByRole('button', { name: '选择此目录' });
    await waitFor(() => expect((ok as HTMLButtonElement).disabled).toBe(false));
    fireEvent.click(ok);
    expect(onChange).toHaveBeenCalledWith('D:\\Projects\\demo');
  });

  it('浏览接口不可用时给出提示并禁用浏览按钮，文本输入仍可用', async () => {
    mockBrowse.mockRejectedValue({ response: { data: { message: '仅管理员可浏览目录' } } });
    render(<WorkspacePathPicker value="" onChange={jest.fn()} />);
    fireEvent.click(screen.getByRole('button', { name: /浏览/ }));
    expect(await screen.findByText('仅管理员可浏览目录')).toBeTruthy();
    fireEvent.click(screen.getByRole('button', { name: /取\s*消/ }));
    await waitFor(() =>
      expect((screen.getByRole('button', { name: /浏览/ }) as HTMLButtonElement).disabled).toBe(true),
    );
    expect((screen.getByLabelText('项目基路径') as HTMLInputElement).disabled).toBe(false);
  });
});

describe('<WorkspacePathFormItems /> 表单接入', () => {
  function FormHarness({ onFinish, initial }: { onFinish: (v: unknown) => void; initial?: Record<string, unknown> }) {
    return (
      <Form layout="vertical" onFinish={onFinish} initialValues={initial}>
        <WorkspacePathFormItems />
        <Button htmlType="submit">提交</Button>
      </Form>
    );
  }

  it('路径非法时拦截提交并展示原因', async () => {
    mockValidate.mockResolvedValue({
      ...okResponse,
      isValid: false,
      exists: false,
      canCreate: false,
      message: '父目录不存在',
    });
    const onFinish = jest.fn();
    render(<FormHarness onFinish={onFinish} />);
    fireEvent.change(screen.getByLabelText('项目基路径'), { target: { value: 'Z:\\nope\\x' } });
    fireEvent.click(screen.getByRole('button', { name: /提\s*交/ }));
    await waitFor(() => expect(screen.getAllByText('父目录不存在').length).toBeGreaterThan(0));
    expect(onFinish).not.toHaveBeenCalled();
  });

  it('目录不存在但勾选自动创建后可提交，值里带 createDirectoryIfMissing', async () => {
    mockValidate.mockResolvedValue({ ...okResponse, isValid: false, exists: false, canCreate: true });
    const onFinish = jest.fn();
    render(<FormHarness onFinish={onFinish} />);
    fireEvent.change(screen.getByLabelText('项目基路径'), { target: { value: 'D:\\Projects\\new-one' } });
    fireEvent.click(await screen.findByRole('checkbox', { name: '目录不存在时自动创建' }));
    fireEvent.click(screen.getByRole('button', { name: /提\s*交/ }));
    await waitFor(() => expect(onFinish).toHaveBeenCalledTimes(1));
    expect(onFinish.mock.calls[0][0]).toMatchObject({
      projectBasePath: 'D:\\Projects\\new-one',
      createDirectoryIfMissing: true,
    });
  });

  it('留空可直接提交（使用系统默认目录），且不触发校验接口', async () => {
    const onFinish = jest.fn();
    render(<FormHarness onFinish={onFinish} />);
    fireEvent.click(screen.getByRole('button', { name: /提\s*交/ }));
    await waitFor(() => expect(onFinish).toHaveBeenCalledTimes(1));
    expect(mockValidate).not.toHaveBeenCalled();
  });
});
