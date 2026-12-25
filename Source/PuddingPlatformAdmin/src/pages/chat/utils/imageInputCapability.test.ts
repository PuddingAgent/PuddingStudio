import {
  BUILTIN_IMAGE_MAX_COUNT,
  BUILTIN_IMAGE_UNSUPPORTED_MESSAGE,
  CLI_ALLOWED_IMAGE_MIME_TYPES,
  CLI_IMAGE_ACCEPT,
  CLI_IMAGE_MAX_COUNT,
  CLI_IMAGE_UNSUPPORTED_ERROR_CODE,
  CLI_IMAGE_UNSUPPORTED_MESSAGE,
  CLI_IMAGE_UNSUPPORTED_SUBMIT_FALLBACK,
  extractImageSendErrorMessage,
  isAllowedImageMimeType,
  isCliImageInputUnsupportedError,
  resolveAgentImageInputCapability,
} from './imageInputCapability';

describe('imageInputCapability', () => {
  describe('resolveAgentImageInputCapability', () => {
    it('优先消费后端下发的 supportsImageInput 布尔值（覆盖驱动兜底）', () => {
      expect(
        resolveAgentImageInputCapability({
          cliDriver: 'dsh',
          supportsImageInput: true,
        }),
      ).toMatchObject({
        supported: true,
        isCliAgent: true,
        unsupportedReason: undefined,
        maxImages: CLI_IMAGE_MAX_COUNT,
        accept: CLI_IMAGE_ACCEPT,
      });

      expect(
        resolveAgentImageInputCapability({
          cliDriver: 'codex',
          supportsImageInput: false,
        }),
      ).toMatchObject({
        supported: false,
        isCliAgent: true,
        unsupportedReason: CLI_IMAGE_UNSUPPORTED_MESSAGE,
      });

      expect(
        resolveAgentImageInputCapability({
          supportsImageInput: false,
        }),
      ).toMatchObject({
        supported: false,
        isCliAgent: false,
        unsupportedReason: BUILTIN_IMAGE_UNSUPPORTED_MESSAGE,
      });
    });

    it('supportsImageInput 缺省时按 CLI 驱动兜底：codex / antigravity 开启，dsh 关闭', () => {
      for (const driver of ['codex', 'CODEX', 'antigravity', 'agy']) {
        expect(
          resolveAgentImageInputCapability({ cliDriver: driver }),
        ).toMatchObject({
          supported: true,
          isCliAgent: true,
          unsupportedReason: undefined,
          maxImages: CLI_IMAGE_MAX_COUNT,
          allowedMimeTypes: CLI_ALLOWED_IMAGE_MIME_TYPES,
          accept: CLI_IMAGE_ACCEPT,
        });
      }

      for (const driver of ['dsh', 'DSH', 'deepseek-harness']) {
        expect(
          resolveAgentImageInputCapability({ cliDriver: driver }),
        ).toMatchObject({
          supported: false,
          isCliAgent: true,
          unsupportedReason: CLI_IMAGE_UNSUPPORTED_MESSAGE,
          maxImages: CLI_IMAGE_MAX_COUNT,
        });
      }
    });

    it('内置智能体缺省 supportsImageInput 时沿用既有视觉能力入口', () => {
      expect(resolveAgentImageInputCapability({})).toMatchObject({
        supported: true,
        isCliAgent: false,
        unsupportedReason: undefined,
        maxImages: BUILTIN_IMAGE_MAX_COUNT,
        allowedMimeTypes: undefined,
        accept: 'image/*',
      });
    });
  });

  describe('isAllowedImageMimeType', () => {
    it('CLI 白名单仅允许 PNG / JPEG / WebP / GIF', () => {
      for (const type of [
        'image/png',
        'image/jpeg',
        'image/jpg',
        'image/webp',
        'image/gif',
      ]) {
        expect(isAllowedImageMimeType({ type }, CLI_ALLOWED_IMAGE_MIME_TYPES)).toBe(
          true,
        );
      }

      for (const type of ['image/bmp', 'image/svg+xml', 'application/pdf', '']) {
        expect(isAllowedImageMimeType({ type }, CLI_ALLOWED_IMAGE_MIME_TYPES)).toBe(
          false,
        );
      }
    });
  });

  describe('extractImageSendErrorMessage & isCliImageInputUnsupportedError', () => {
    it('识别 HTTP 400 cli_image_input_unsupported 并优先采用后端中文 message', () => {
      const axiosErr = Object.assign(new Error('Request failed with status code 400'), {
        response: {
          status: 400,
          data: {
            code: CLI_IMAGE_UNSUPPORTED_ERROR_CODE,
            message: '当前所选 DSH 工具暂不支持图片附件，请移除图片后重发。',
          },
        },
      });

      expect(isCliImageInputUnsupportedError(axiosErr)).toBe(true);
      expect(extractImageSendErrorMessage(axiosErr, '发送失败')).toBe(
        '当前所选 DSH 工具暂不支持图片附件，请移除图片后重发。',
      );
    });

    it('后端未提供中文 message 时回落友好中文兜底文案', () => {
      const englishErr = {
        response: {
          status: 400,
          data: {
            code: CLI_IMAGE_UNSUPPORTED_ERROR_CODE,
            message: 'CLI driver does not support image inputs.',
          },
        },
      };
      const bareErr = {
        response: {
          status: 400,
          data: {
            code: CLI_IMAGE_UNSUPPORTED_ERROR_CODE,
          },
        },
      };

      expect(isCliImageInputUnsupportedError(englishErr)).toBe(true);
      expect(extractImageSendErrorMessage(englishErr, '发送失败')).toBe(
        CLI_IMAGE_UNSUPPORTED_SUBMIT_FALLBACK,
      );
      expect(extractImageSendErrorMessage(bareErr, '发送失败')).toBe(
        CLI_IMAGE_UNSUPPORTED_SUBMIT_FALLBACK,
      );
    });

    it('普通错误保留原 Error.message', () => {
      const err = new Error('network unavailable');
      expect(isCliImageInputUnsupportedError(err)).toBe(false);
      expect(extractImageSendErrorMessage(err, '发送失败')).toBe(
        'network unavailable',
      );
    });
  });
});
