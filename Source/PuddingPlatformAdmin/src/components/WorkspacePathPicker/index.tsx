import { plainText } from '@/taskPresentation';
/**
 * WorkspacePathPicker — 工作区「项目基路径」选择器（受控，兼容 antd Form.Item）。
 *
 * 能力：
 * - 路径文本输入（浏览器 / 非管理员 / 接口不可用时的降级形态，始终可用）；
 * - 「浏览…」优先使用桌面原生选择器，不可用时通过 GET /api/filesystem/directories 逐级浏览；
 * - 即时校验（400ms 防抖）：调用 POST /api/filesystem/validate-directory，永不带 createDirectoryIfMissing；
 * - 校验接口不可用（403/404/网络）→ 提示「无法在线校验」，不阻塞，由服务端提交时强校验。
 *
 * <WorkspacePathFormItems /> 是接入 antd Form 的一站式封装（路径 + 自动创建勾选 + 提交时校验规则）。
 */
import {
  ArrowUpOutlined,
  CheckCircleFilled,
  CloseCircleFilled,
  FolderOpenOutlined,
  FolderOutlined,
  InfoCircleFilled,
  LoadingOutlined,
} from '@ant-design/icons';
import { Alert, Button, Checkbox, Form, Input, Modal, Space, Spin, Tag, Typography } from 'antd';
import React, { useCallback, useEffect, useRef, useState } from 'react';
import { isNativeFolderPickerAvailable, pickFolderNative } from '@/pages/chat/integration/folderPicker';
import {
  browseDirectories,
  type BrowseDirectoriesResponse,
} from '@/services/platform/api';
import {
  checkWorkspacePath,
  extractApiErrorMessage,
  isBlockingStatus,
  type PathCheckResult,
} from './pathValidation';

const { Text } = Typography;

export const PATH_VALIDATE_DEBOUNCE_MS = 400;

export interface WorkspacePathPickerProps {
  value?: string;
  onChange?: (value: string) => void;
  /** 由 Form.Item 注入（validateTrigger=onBlur 时触发提交前校验） */
  onBlur?: () => void;
  /** 仅影响校验文案：目录不存在时是否会在保存时自动创建 */
  createIfMissing?: boolean;
  /** 编辑工作区时传入自身 ID，校验时排除「已被自己占用」 */
  excludeWorkspaceId?: string;
  disabled?: boolean;
  /** 校验状态变化回调（供宿主做提交拦截等） */
  onCheckChange?: (result: PathCheckResult) => void;
}

const STATUS_ICON: Record<PathCheckResult['status'], React.ReactNode> = {
  idle: <InfoCircleFilled style={{ color: 'var(--ant-color-text-tertiary, #8c8c8c)' }} />,
  checking: <LoadingOutlined />,
  valid: <CheckCircleFilled style={{ color: 'var(--ant-color-success, #52c41a)' }} />,
  'will-create': <CheckCircleFilled style={{ color: 'var(--ant-color-success, #52c41a)' }} />,
  'needs-create': <CloseCircleFilled style={{ color: 'var(--ant-color-warning, #faad14)' }} />,
  invalid: <CloseCircleFilled style={{ color: 'var(--ant-color-error, #ff4d4f)' }} />,
  unavailable: <InfoCircleFilled style={{ color: 'var(--ant-color-warning, #faad14)' }} />,
};

const STATUS_TEXT_TYPE: Record<PathCheckResult['status'], 'secondary' | 'success' | 'warning' | 'danger'> = {
  idle: 'secondary',
  checking: 'secondary',
  valid: 'success',
  'will-create': 'success',
  'needs-create': 'warning',
  invalid: 'danger',
  unavailable: 'warning',
};

export const WorkspacePathPicker: React.FC<WorkspacePathPickerProps> = ({
  value,
  onChange,
  onBlur,
  createIfMissing = false,
  excludeWorkspaceId,
  disabled,
  onCheckChange,
}) => {
  const [check, setCheck] = useState<PathCheckResult>({ status: 'idle' });
  const [browseOpen, setBrowseOpen] = useState(false);
  const [picking, setPicking] = useState(false);
  const activePicker = useRef<AbortController | null>(null);
  const [browseLoading, setBrowseLoading] = useState(false);
  const [browseError, setBrowseError] = useState<string | null>(null);
  const [browseData, setBrowseData] = useState<BrowseDirectoriesResponse | null>(null);
  /** 浏览接口彻底不可用（根列表也失败）→ 禁用浏览按钮，降级为纯文本输入 */
  const [browseUnavailable, setBrowseUnavailable] = useState(false);
  const browseSeq = useRef(0);
  const onCheckChangeRef = useRef(onCheckChange);
  onCheckChangeRef.current = onCheckChange;

  const { status: itemStatus } = Form.Item.useStatus();

  // ── 即时校验（防抖 + 过期丢弃）────────────────────────────
  useEffect(() => {
    const trimmed = (value ?? '').trim();
    if (!trimmed) {
      const idle: PathCheckResult = { status: 'idle', message: '留空则使用系统默认工作区目录' };
      setCheck(idle);
      onCheckChangeRef.current?.(idle);
      return undefined;
    }
    setCheck({ status: 'checking', message: '正在校验…' });
    const controller = new AbortController();
    const timer = setTimeout(async () => {
      const result = await checkWorkspacePath(trimmed, {
        createIfMissing,
        excludeWorkspaceId,
        signal: controller.signal,
      });
      if (controller.signal.aborted) return;
      setCheck(result);
      onCheckChangeRef.current?.(result);
    }, PATH_VALIDATE_DEBOUNCE_MS);
    return () => {
      clearTimeout(timer);
      controller.abort();
    };
  }, [value, createIfMissing, excludeWorkspaceId]);

  // ── 目录浏览 ───────────────────────────────────────────────
  const loadDirectories = useCallback(async (path: string | null | undefined, allowFallbackToRoot: boolean) => {
    const seq = ++browseSeq.current;
    setBrowseLoading(true);
    setBrowseError(null);
    try {
      const data = await browseDirectories(path);
      if (seq !== browseSeq.current) return;
      setBrowseData(data);
    } catch (err) {
      if (seq !== browseSeq.current) return;
      if (path && allowFallbackToRoot) {
        // 当前输入的路径不可浏览（不存在 / 被黑名单）→ 回到盘符根列表，并保留错误提示
        try {
          const root = await browseDirectories(null);
          if (seq !== browseSeq.current) return;
          setBrowseData(root);
          setBrowseError(extractApiErrorMessage(err, '该路径不可浏览，已回到根目录列表'));
          return;
        } catch (rootErr) {
          if (seq !== browseSeq.current) return;
          setBrowseUnavailable(true);
          setBrowseError(extractApiErrorMessage(rootErr, '无法浏览服务器目录，请直接输入路径'));
          return;
        }
      }
      setBrowseUnavailable(true);
      setBrowseError(extractApiErrorMessage(err, '无法浏览服务器目录，请直接输入路径'));
    } finally {
      if (seq === browseSeq.current) setBrowseLoading(false);
    }
  }, []);

  // 用户手动修改、切换工作区或关闭表单后，旧选择不能再覆盖输入或打开降级弹窗。
  useEffect(() => () => activePicker.current?.abort(), [value, excludeWorkspaceId, disabled]);

  const openBrowse = async () => {
    if (activePicker.current) return;
    if (isNativeFolderPickerAvailable()) {
      const controller = new AbortController();
      activePicker.current = controller;
      setPicking(true);
      const result = await pickFolderNative({ signal: controller.signal });
      activePicker.current = null;
      setPicking(false);
      if (controller.signal.aborted || result.status === 'cancelled') return;
      if (result.status === 'picked') {
        onChange?.(result.path);
        return;
      }
    }

    setBrowseOpen(true);
    setBrowseData(null);
    const start = (value ?? '').trim();
    void loadDirectories(start || null, true);
  };

  const confirmBrowse = () => {
    if (browseData?.currentPath) onChange?.(browseData.currentPath);
    setBrowseOpen(false);
  };

  const hideBlockingMessage = itemStatus === 'error' && isBlockingStatus(check.status);

  return (
    <div className="pa-workspace-path-picker">
      <Space.Compact style={{ width: '100%' }}>
        <Input
          aria-label="项目基路径"
          allowClear
          disabled={disabled}
          value={value}
          placeholder="例如 D:\Projects\my-app（留空使用系统默认目录）"
          onChange={(event) => onChange?.(event.target.value)}
          onBlur={() => onBlur?.()}
        />
        <Button
          icon={<FolderOpenOutlined />}
          disabled={disabled || browseUnavailable || picking}
          loading={picking}
          title={browseUnavailable ? '无法浏览服务器目录，请直接输入路径' : undefined}
          onClick={openBrowse}
        >
          浏览…
        </Button>
      </Space.Compact>

      {!hideBlockingMessage && check.message && (
        <div role="status" aria-live="polite" style={{ marginTop: 6, fontSize: 13 }}>
          <Space size={6} align="start">
            {STATUS_ICON[check.status]}
            <Text type={STATUS_TEXT_TYPE[check.status]}>{plainText(check.message)}</Text>
          </Space>
          {check.normalizedPath && check.normalizedPath !== (value ?? '').trim() && (
            <div style={{ marginTop: 2 }}>
              <Text type="secondary">将规范化为：<Text code>{check.normalizedPath}</Text></Text>
            </div>
          )}
          {!!check.boundWorkspaceIds?.length && (
            <div style={{ marginTop: 2 }}>
              <Text type="warning">该目录已绑定到工作区：{check.boundWorkspaceIds.join('、')}</Text>
            </div>
          )}
        </div>
      )}

      <Modal
        title="选择项目基路径"
        open={browseOpen}
        onCancel={() => setBrowseOpen(false)}
        onOk={confirmBrowse}
        okText="选择此目录"
        cancelText="取消"
        okButtonProps={{ disabled: !browseData?.currentPath }}
        width={560}
        destroyOnHidden
      >
        {browseError && (
          <Alert type={browseUnavailable ? 'error' : 'warning'} showIcon message={browseError} style={{ marginBottom: 12 }} />
        )}
        <Spin spinning={browseLoading}>
          {browseData && (
            <div>
              {!!browseData.shortcuts?.length && (
                <div style={{ marginBottom: 12 }}>
                  <Space size={[6, 6]} wrap>
                    {browseData.shortcuts.map((shortcut) => (
                      <Button
                        key={shortcut.fullPath}
                        size="small"
                        onClick={() => void loadDirectories(shortcut.fullPath, false)}
                      >
                        {shortcut.name}
                      </Button>
                    ))}
                  </Space>
                </div>
              )}
              <div style={{ marginBottom: 8, display: 'flex', alignItems: 'center', gap: 8 }}>
                <Button
                  size="small"
                  icon={<ArrowUpOutlined />}
                  disabled={!browseData.currentPath}
                  onClick={() => void loadDirectories(browseData.parentPath ?? null, false)}
                >
                  上级
                </Button>
                <Text type="secondary">当前位置：</Text>
                <Text code>{browseData.currentPath ?? '（请选择盘符或快捷入口）'}</Text>
              </div>
              <div style={{ maxHeight: 320, overflowY: 'auto', border: '1px solid var(--ant-color-border-secondary, #f0f0f0)', borderRadius: 6 }}>
                {browseData.directories.length === 0 ? (
                  <div style={{ padding: 16 }}>
                    <Text type="secondary">{browseData.currentPath ? '此目录下没有子目录' : '从上方盘符或快捷入口开始'}</Text>
                  </div>
                ) : (
                  browseData.directories.map((dir) => (
                    <Button
                      key={dir.fullPath}
                      type="text"
                      block
                      icon={<FolderOutlined />}
                      style={{ textAlign: 'left', justifyContent: 'flex-start' }}
                      onClick={() => void loadDirectories(dir.fullPath, false)}
                    >
                      <span>{dir.name}</span>
                      {dir.isGitRepo && <Tag color="blue" style={{ marginLeft: 8 }}>Git</Tag>}
                    </Button>
                  ))
                )}
              </div>
            </div>
          )}
        </Spin>
      </Modal>
    </div>
  );
};

export interface WorkspacePathFormItemsProps {
  /** 编辑场景传入当前工作区 ID */
  excludeWorkspaceId?: string;
  label?: React.ReactNode;
  /** 表单字段名（默认 projectBasePath / createDirectoryIfMissing，与后端 DTO 对齐） */
  pathName?: string;
  createName?: string;
}

/**
 * antd Form 一站式接入：路径输入 + 「目录不存在时自动创建」勾选 + 提交时校验规则。
 * 提交时用 buildCreateProjectBasePathPayload / buildEditProjectBasePathPayload 取值。
 */
export const WorkspacePathFormItems: React.FC<WorkspacePathFormItemsProps> = ({
  excludeWorkspaceId,
  label = '项目基路径',
  pathName = 'projectBasePath',
  createName = 'createDirectoryIfMissing',
}) => {
  const form = Form.useFormInstance();
  const path = Form.useWatch(pathName, form) as string | undefined;
  const createIfMissing = Boolean(Form.useWatch(createName, form));

  return (
    <>
      <Form.Item
        name={pathName}
        label={label}
        extra="Agent 默认在该目录下读写文件、执行命令；留空则使用系统默认工作区目录。"
        validateTrigger={['onBlur']}
        rules={[
          ({ getFieldValue }) => ({
            validator: async (_rule, current: string | undefined) => {
              const result = await checkWorkspacePath(current, {
                createIfMissing: Boolean(getFieldValue(createName)),
                excludeWorkspaceId,
              });
              if (isBlockingStatus(result.status)) {
                throw new Error(result.message || '路径不可用');
              }
            },
          }),
        ]}
      >
        <WorkspacePathPicker createIfMissing={createIfMissing} excludeWorkspaceId={excludeWorkspaceId} />
      </Form.Item>
      {!!path?.trim() && (
        <Form.Item name={createName} valuePropName="checked" style={{ marginTop: -8 }}>
          <Checkbox>目录不存在时自动创建</Checkbox>
        </Form.Item>
      )}
    </>
  );
};

export default WorkspacePathPicker;
