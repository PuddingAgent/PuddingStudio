import { fireEvent, render, screen, waitFor } from '@testing-library/react';
import { message } from 'antd';
import * as React from 'react';
import { uploadVisionArtifact } from '@/services/platform/api';
import {
  CLI_IMAGE_ACCEPT,
  CLI_IMAGE_UNSUPPORTED_ERROR_CODE,
  CLI_IMAGE_UNSUPPORTED_MESSAGE,
  CLI_IMAGE_UNSUPPORTED_SUBMIT_FALLBACK,
} from '../utils/imageInputCapability';
import { createVoiceInputAdapter } from '../hooks/cloudVoiceInput';
import IntentConsole from './IntentConsole';

jest.mock('../studio/StudioContext', () => ({ useStudio: jest.fn() }));
jest.mock('../hooks/cloudVoiceInput', () => ({
  createVoiceInputAdapter: jest.fn(),
}));

jest.mock('@/services/platform/api', () => ({
  getCacheDiagnostics: jest.fn(),
  getCliSessionUsage: jest.fn(),
  getContextHealth: jest.fn(),
  getSubconsciousDebugState: jest.fn(),
  listLlmProviders: jest.fn(),
  uploadVisionArtifact: jest.fn(),
}));

jest.mock('@/pages/index-status/api', () => ({
  ...jest.requireActual('@/pages/index-status/api'),
  getIndexStatus: jest.fn(),
}));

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

jest.mock('./CommandPalette', () => ({
  __esModule: true,
  COMMANDS: [],
  filterCommands: () => [],
  default: () => null,
}));

const voiceAdapter = {
  isSupported: () => true,
  start: jest.fn(),
};

const cameraAdapter = {
  isSupported: () => true,
  startPreview: jest.fn(),
};

const baseProps = {
  canViewSystemDiagnostics: false,
  inputValue: '',
  onInputChange: jest.fn(),
  onKeyDown: jest.fn(),
  loading: false,
  onSend: jest.fn(),
  onStop: jest.fn(),
  onExport: jest.fn(),
  disabled: false,
  workspaceId: 'default',
  tLimit: 1000,
  tUsed: 100,
  tPct: 10,
  status: 'idle' as const,
  cameraInputAdapter: cameraAdapter,
};

function makeImageFile(name: string, type = 'image/png') {
  return new File(['img-bytes'], name, { type });
}

describe('IntentConsole CLI 图片输入能力联动', () => {
  let warningSpy: jest.SpyInstance;
  let errorSpy: jest.SpyInstance;

  beforeEach(() => {
    jest.clearAllMocks();
    (createVoiceInputAdapter as jest.Mock).mockReturnValue(voiceAdapter);
    (URL.createObjectURL as jest.Mock).mockImplementation(
      (file: File) => `blob:${file.name}`,
    );
    URL.revokeObjectURL = jest.fn();
    global.Image = class {
      naturalWidth = 128;
      naturalHeight = 96;
      onload: (() => void) | null = null;
      onerror: (() => void) | null = null;
      set src(_value: string) {
        this.onload?.();
      }
    } as unknown as typeof Image;
    warningSpy = jest.spyOn(message, 'warning').mockImplementation(() => undefined as never);
    errorSpy = jest.spyOn(message, 'error').mockImplementation(() => undefined as never);
  });

  afterEach(() => {
    warningSpy.mockRestore();
    errorSpy.mockRestore();
  });

  it.each(['codex', 'antigravity'])(
    '%s CLI 智能体（无 supportsImageInput 字段兜底）启用图片/摄像头并支持仅发图不打字',
    async (driver) => {
      const sendWithMetadata = jest.fn(async () => {});
      (uploadVisionArtifact as jest.Mock).mockResolvedValueOnce({
        artifactId: `vision-${driver}-1`,
        mimeType: 'image/png',
        capturedAt: 1,
      });

      render(
        <IntentConsole
          {...baseProps}
          cliDriver={driver}
          onSendWithMetadata={sendWithMetadata}
        />,
      );

      // 打开 `+` 菜单，图片与摄像头均可用
      fireEvent.click(screen.getByTestId('composer-menu'));
      const imageBtn = (await screen.findByRole('button', {
        name: '上传图片视觉输入',
      })) as HTMLButtonElement;
      const cameraBtn = screen.getByRole('button', {
        name: '打开摄像头视觉输入',
      }) as HTMLButtonElement;
      expect(imageBtn.disabled).toBe(false);
      expect(cameraBtn.disabled).toBe(false);
      expect(screen.queryByTestId('composer-image-unsupported-hint')).toBeNull();

      // 文件选择器 accept 限定为 PNG/JPEG/WebP/GIF
      const fileInput = screen.getByTestId('image-file-input') as HTMLInputElement;
      expect(fileInput.getAttribute('accept')).toBe(CLI_IMAGE_ACCEPT);

      // 不输入文字，直接粘贴一张截图并发送
      const screenshot = makeImageFile('shot.png', 'image/png');
      fireEvent.paste(screen.getByTestId('chat-input'), {
        clipboardData: { files: [screenshot] },
      });
      expect(screen.getAllByTestId('image-preview-item')).toHaveLength(1);

      const sendBtn = screen.getByTestId('chat-send') as HTMLButtonElement;
      expect(sendBtn.disabled).toBe(false);
      fireEvent.click(sendBtn);

      await waitFor(() => expect(sendWithMetadata).toHaveBeenCalledTimes(1));
      expect(sendWithMetadata).toHaveBeenCalledWith(
        '',
        expect.objectContaining({
          inputMode: 'image',
          imageCount: '1',
        }),
        [{ type: 'image', artifactId: `vision-${driver}-1`, detail: 'original' }],
      );
      expect(screen.queryByTestId('image-preview-list')).toBeNull();
    },
  );

  it('CLI 智能体执行单轮最多 4 张图片与 PNG/JPEG/WebP/GIF 格式校验', () => {
    render(
      <IntentConsole
        {...baseProps}
        cliDriver="codex"
        supportsImageInput
        onSendWithMetadata={jest.fn(async () => {})}
      />,
    );

    const fileInput = screen.getByTestId('image-file-input');

    // 1. 不支持的格式（BMP / SVG）被忽略并提示允许格式
    fireEvent.change(fileInput, {
      target: {
        files: [makeImageFile('unsupported.bmp', 'image/bmp')],
      },
    });
    expect(screen.queryByTestId('image-preview-list')).toBeNull();
    expect(warningSpy).toHaveBeenCalledWith(
      expect.stringContaining('PNG / JPEG / WebP / GIF'),
    );

    // 2. 允许的 4 种格式可一次入队（共 4 张）
    fireEvent.change(fileInput, {
      target: {
        files: [
          makeImageFile('a.png', 'image/png'),
          makeImageFile('b.jpg', 'image/jpeg'),
          makeImageFile('c.webp', 'image/webp'),
          makeImageFile('d.gif', 'image/gif'),
        ],
      },
    });
    expect(screen.getAllByTestId('image-preview-item')).toHaveLength(4);

    // 3. 第 5 张超限被拦截并给出友好提示
    warningSpy.mockClear();
    fireEvent.change(fileInput, {
      target: {
        files: [makeImageFile('e.png', 'image/png')],
      },
    });
    expect(screen.getAllByTestId('image-preview-item')).toHaveLength(4);
    expect(warningSpy).toHaveBeenCalledWith(
      expect.stringContaining('每轮最多发送 4 张图片'),
    );
  });

  it('DSH CLI 智能体禁用图片与摄像头入口并拦截粘贴与拖拽图片', async () => {
    const sendWithMetadata = jest.fn(async () => {});
    render(
      <IntentConsole
        {...baseProps}
        cliDriver="dsh"
        onSendWithMetadata={sendWithMetadata}
      />,
    );

    // 1. 打开 `+` 菜单：图片和摄像头按钮均禁用且带清晰提示文案
    fireEvent.click(screen.getByTestId('composer-menu'));
    const disabledButtons = (await screen.findAllByRole('button', {
      name: CLI_IMAGE_UNSUPPORTED_MESSAGE,
    })) as HTMLButtonElement[];
    expect(disabledButtons).toHaveLength(2);
    for (const btn of disabledButtons) {
      expect(btn.disabled).toBe(true);
      expect(btn.getAttribute('title')).toBe(CLI_IMAGE_UNSUPPORTED_MESSAGE);
    }
    expect(screen.getByTestId('composer-image-unsupported-hint').textContent).toBe(
      CLI_IMAGE_UNSUPPORTED_MESSAGE,
    );

    // 2. 粘贴截图被即时拦截并温和提示，严禁入队或上传
    const pasted = makeImageFile('paste.png', 'image/png');
    fireEvent.paste(screen.getByTestId('chat-input'), {
      clipboardData: { files: [pasted] },
    });
    expect(warningSpy).toHaveBeenCalledWith(CLI_IMAGE_UNSUPPORTED_MESSAGE);
    expect(screen.queryByTestId('image-preview-list')).toBeNull();

    // 3. 拖拽图片被即时拦截并温和提示，且不点亮拖拽高亮
    warningSpy.mockClear();
    const surface = screen.getByTestId('voice-composer');
    fireEvent.dragEnter(surface, {
      dataTransfer: { types: ['Files'], files: [pasted] },
    });
    expect(surface.getAttribute('data-image-drag')).toBeNull();
    fireEvent.drop(surface, {
      dataTransfer: { types: ['Files'], files: [pasted] },
    });
    expect(warningSpy).toHaveBeenCalledWith(CLI_IMAGE_UNSUPPORTED_MESSAGE);
    expect(screen.queryByTestId('image-preview-list')).toBeNull();
    expect(uploadVisionArtifact).not.toHaveBeenCalled();
    expect(sendWithMetadata).not.toHaveBeenCalled();
  });

  it('后端返回 HTTP 400 cli_image_input_unsupported 时展示友好中文提示且保留原有草稿', async () => {
    (uploadVisionArtifact as jest.Mock).mockResolvedValueOnce({
      artifactId: 'vision-1',
      mimeType: 'image/png',
      capturedAt: 1,
    });
    const sendWithMetadata = jest.fn(async () => {
      throw Object.assign(new Error('Request failed with status code 400'), {
        response: {
          status: 400,
          data: {
            code: CLI_IMAGE_UNSUPPORTED_ERROR_CODE,
            message: '当前所选 CLI 驱动暂不支持图片输入，请删除图片后重试。',
          },
        },
      });
    });

    function ControlledComposer() {
      const [value, setValue] = React.useState('请帮我排查这个日志问题');
      return (
        <IntentConsole
          {...baseProps}
          cliDriver="codex"
          supportsImageInput
          inputValue={value}
          onInputChange={setValue}
          onSendWithMetadata={sendWithMetadata}
        />
      );
    }

    render(<ControlledComposer />);

    fireEvent.change(screen.getByTestId('image-file-input'), {
      target: { files: [makeImageFile('err.png', 'image/png')] },
    });
    fireEvent.click(screen.getByTestId('chat-send'));

    await waitFor(() => expect(errorSpy).toHaveBeenCalledTimes(1));
    expect(errorSpy).toHaveBeenCalledWith(
      '当前所选 CLI 驱动暂不支持图片输入，请删除图片后重试。',
    );
    // 原有文字草稿保留不丢失，待发图片也保留便于用户手动移除
    expect((screen.getByTestId('chat-input') as HTMLTextAreaElement).value).toBe(
      '请帮我排查这个日志问题',
    );
    expect(screen.getAllByTestId('image-preview-item')).toHaveLength(1);
  });

  it('后端 400 cli_image_input_unsupported 未带中文 message 时展示兜底中文文案且保留草稿', async () => {
    (uploadVisionArtifact as jest.Mock).mockResolvedValueOnce({
      artifactId: 'vision-2',
      mimeType: 'image/png',
      capturedAt: 1,
    });
    const sendWithMetadata = jest.fn(async () => {
      throw {
        response: {
          status: 400,
          data: {
            code: CLI_IMAGE_UNSUPPORTED_ERROR_CODE,
          },
        },
      };
    });

    function ControlledComposer() {
      const [value, setValue] = React.useState('保留草稿内容');
      return (
        <IntentConsole
          {...baseProps}
          cliDriver="antigravity"
          supportsImageInput
          inputValue={value}
          onInputChange={setValue}
          onSendWithMetadata={sendWithMetadata}
        />
      );
    }

    render(<ControlledComposer />);

    fireEvent.change(screen.getByTestId('image-file-input'), {
      target: { files: [makeImageFile('err2.png', 'image/png')] },
    });
    fireEvent.click(screen.getByTestId('chat-send'));

    await waitFor(() =>
      expect(errorSpy).toHaveBeenCalledWith(CLI_IMAGE_UNSUPPORTED_SUBMIT_FALLBACK),
    );
    expect((screen.getByTestId('chat-input') as HTMLTextAreaElement).value).toBe(
      '保留草稿内容',
    );
  });
});
