// ── InputArea：安静胶囊 Composer + 轻反馈带 ────────
import {
  AudioOutlined,
  DeleteOutlined,
  DownOutlined,
  LoadingOutlined,
  PlusOutlined,
  ArrowUpOutlined,
  StopOutlined,
  ThunderboltOutlined,
} from '@ant-design/icons';
import { Dropdown, message, Modal, Popover, Tooltip } from 'antd';
import { useViewportMode } from '@/hooks/useViewportMode';
import { useStudio } from '../studio/StudioContext';
import { StudioContextManager } from '../studio/StudioContextManager';
import {checkReferences,fileError} from '../references/fileTreeApi';
import {
  NO_REFERENCES,
  composeMessage,
  type DraftReference,
} from '../references/referenceDrafts';
import { useScopedDraft } from '../hooks/useScopedDraft';
import React, { useCallback, useEffect, useRef, useState } from 'react';
import {
  type CacheDiagnosticsReport,
  type CliSessionUsage,
  type ContextHealthSnapshot,
  type TokenUsageDto,
  type TurnTimings,
  getCacheDiagnostics,
  getCliSessionUsage,
  getContextHealth,
  getSubconsciousDebugState,
  listLlmProviders,
  uploadVisionArtifact,
} from '@/services/platform/api';
import { getIndexStatus } from '@/pages/index-status/api';
import {
  type BrowserCameraInputAdapter,
  defaultBrowserCameraInputAdapter,
} from '../hooks/browserCameraInput';
import type {
  BrowserVoiceInputAdapter,
  BrowserVoiceInputHandle,
} from '../hooks/browserVoiceInput';
import {
  type BrowserVoiceOutputAdapter,
  defaultBrowserVoiceOutputAdapter,
} from '../hooks/browserVoiceOutput';
import { createVoiceInputAdapter } from '../hooks/cloudVoiceInput';
import { createVoiceDraft } from '../hooks/voiceDraft';
import { useHoldToTalk } from '../hooks/useHoldToTalk';
import { createSilenceStop } from '../hooks/voiceSilenceStop';
import type { ChatInteractionQueueItem } from '../hooks/useChatState';

import { useChatStyles } from '../styles';
import { subscribeComposerInsert } from '../integration/composerInsert';
import type { PermissionMode } from '../types/chatStateTypes';

import ComposerTextInput, {
  type ComposerTextInputHandle,
} from './ComposerTextInput';
import ComposerProgress from './ComposerProgress';
import type { ComposerActivity } from './composerActivity';
import ComposerActionMenu from './ComposerActionMenu';

// 技能面板按需加载：低频交互，且 chat 首屏有硬性包预算（scripts/check-chat-bundle-budget.cjs）。
const SkillPalette =
  process.env.NODE_ENV === 'test'
    ? (require('./SkillPalette')
        .default as typeof import('./SkillPalette').default)
    : React.lazy(() => import('./SkillPalette'));
// 技能管理（模态内复用 skill-management 的 SkillsTab）同样按需加载：
// 它是 632 行的重组件，直接进 chat 首屏包会顶破 check-chat-bundle-budget 的硬预算。
// 与 SkillPalette 不同，这里不用 test 分支的 require：没有测试直接渲染它，
// 模态默认关闭 ⇒ 纯 lazy 即可让测试完全不加载它。
const SkillsTabLazy = React.lazy(
  () => import('../../skill-management/SkillsTab'),
);
// 仅展开「更多」时加载诊断抽屉、整理记录与偏好选择器。
const ComposerMore =
  process.env.NODE_ENV === 'test'
    ? (require('./ComposerMore').default as typeof import('./ComposerMore').default)
    : React.lazy(() => import('./ComposerMore'));
import { isCompactionInProgress } from '../hooks/useCompaction';

import type { ComposerRuntimeSummary } from './ComposerStatusDetails';
import {
  UNKNOWN_SERVICE_SIGNALS,
  type RuntimeServiceSignals,
  deriveBackgroundMemoryStatus,
  deriveContextServiceStatus,
  deriveIndexServiceStatus,
  deriveModelServiceStatus,
  isContextWindowUnresolved,
  toInputUnavailableReason,
} from './serviceStatus';
import MessageQueueDropdown from './MessageQueueDropdown';

import { normalizeVisionArtifactFile } from './visionArtifactImage';
import {
  CLI_IMAGE_UNSUPPORTED_MESSAGE,
  extractImageSendErrorMessage,
  isAllowedImageMimeType,
  resolveAgentImageInputCapability,
} from '../utils/imageInputCapability';

const CameraInputModal =
  process.env.NODE_ENV === 'test'
    ? (require('./CameraInputModal')
        .default as typeof import('./CameraInputModal').default)
    : React.lazy(() => import('./CameraInputModal'));

/** `+` 菜单与技能子面板横向并排（级联 flyout，参照 WorkBuddy）。 */
const composerMenuRowStyle: React.CSSProperties = {
  display: 'flex',
  alignItems: 'flex-start',
};

/** 子面板与主菜单的分隔：细左边线，保留“同属一个菜单”的整体感。 */
const composerSkillFlyoutStyle: React.CSSProperties = {
  marginLeft: 4,
  paddingLeft: 8,
  borderLeft:
    '1px solid color-mix(in srgb, var(--earth-brown, #5c4a3a) 12%, transparent)',
};

const pendingSkillsRowStyle: React.CSSProperties = {
  display: 'flex',
  flexWrap: 'wrap',
  gap: 6,
  padding: '6px 4px 2px',
};

const skillChipStyle: React.CSSProperties = {
  display: 'inline-flex',
  alignItems: 'center',
  gap: 2,
  padding: '2px 4px 2px 8px',
  fontSize: 12,
  borderRadius: 999,
  background: 'color-mix(in srgb, var(--text-primary) 8%, transparent)',
  color: 'var(--text-primary)',
};

const skillChipRemoveStyle: React.CSSProperties = {
  border: 'none',
  background: 'transparent',
  cursor: 'pointer',
  fontSize: 13,
  lineHeight: 1,
  padding: '0 2px',
  color: 'inherit',
};

/** Composer 的聊天状态 */
export type ChatStatus =
  | 'idle'
  | 'initializing'
  | 'composing'
  | 'thinking'
  | 'tool_executing'
  | 'streaming'
  | 'completed'
  | 'error';

/** chatState → 自然语言状态文案 */
const STATUS_LABEL: Record<ChatStatus, string> = {
  idle: '',
  initializing: '· 正在连接…',
  composing: '',
  // 措辞不得与「压缩上下文」撞车：用户会把「整理上下文」读成压缩，
  // 从而以为系统在压缩（用户反馈 2026-09-19）。
  thinking: '· 正在思考…',
  tool_executing: '· 正在执行当前步骤…',
  streaming: '· 正在生成回复…',
  completed: '· 已完成',
  error: '· 出错了，可重试',
};

const getRequestErrorMessage = (error: unknown, fallback: string): string =>
  extractImageSendErrorMessage(error, fallback);

/** 读取图片尺寸；解析失败或非图片时返回 undefined */
const readImageDimensions = (
  file: File,
): Promise<{ width: number; height: number } | undefined> =>
  new Promise((resolve) => {
    const url = URL.createObjectURL(file);
    const img = new Image();
    img.onload = () => {
      resolve({ width: img.naturalWidth, height: img.naturalHeight });
      URL.revokeObjectURL(url);
    };
    img.onerror = () => {
      resolve(undefined);
      URL.revokeObjectURL(url);
    };
    img.src = url;
  });

interface PendingComposerImage {
  id: string;
  file: File;
  previewUrl: string;
}

interface IntentConsoleProps {
  canViewSystemDiagnostics?: boolean;
  inputValue: string;
  onInputChange: (v: string) => void;
  onKeyDown: (e: React.KeyboardEvent<HTMLTextAreaElement>) => void;
  loading: boolean;
  interactionQueue?: ChatInteractionQueueItem[];
  onUpdateQueuedInteraction?: (id: string, text: string) => void;
  onDeleteQueuedInteraction?: (id: string) => void;
    onSendQueuedInteractionNow?: (id: string) => Promise<void>;
  onSteerQueuedInteraction?: (id: string) => Promise<void>;
  /** P1#6：本地待发队列拖拽重排 */
  onReorderQueuedInteraction?: (fromId: string, toId: string) => void;
  /** P1#6：取消全部（中止当前请求 + 清空待发队列） */
  onStopAll?: () => void;
  // 兜底发送同样要能带 metadata：思考强度是产品级选择，
  // 任何一条发送路径丢掉它都会让界面显示与实际强度不一致（静默回落 high）。
  onSend: (draft: string, metadata?: Record<string, string>) => void;
  onSendWithMetadata?: (
    content: string,
    metadata: Record<string, string>,
    imageParts?: { type: 'image'; artifactId: string; detail?: 'original' | 'low' | 'high' | 'auto' }[],
  ) => Promise<void> | void;
  onStop: () => void;
  /**
   * 运行中把当前草稿补充给正在执行的 Turn（Steering）。
   * 返回是否被受理；失败时由调用方保留草稿。
   * 与 Ctrl/Cmd+Enter 走同一提交链，鼠标键盘语义一致。
   */
  onSteerCurrent?: (text: string) => Promise<boolean> | boolean;
  onExport: () => void;
  onOpenDevDetails?: () => void;
  disabled: boolean;
  tLimit: number;
  tUsed: number;
  tPct: number;
  status: ChatStatus;
  activity?: ComposerActivity;
  sessionId?: string | null;
  cliDriver?: string;
  cliModelId?: string;
  /** 后端权威声明的聊天框图片输入能力；缺省时按 cliDriver / 内置模型兜底。 */
  supportsImageInput?: boolean;
  workspaceId?: string;
  dreamAgentId?: string;
  cacheHitTokens?: number;
  cacheMissTokens?: number;
  cacheHitRate?: number;
  /** 本 Turn 的后端耗时明细（`turn.completed` 帧携带）；未采集为 undefined。 */
  balanceIndicator?: React.ReactNode;
  turnTimings?: TurnTimings;
  /** 最近一次 usage（输入/输出 token）；未采集为 undefined。 */
  latestUsage?: TokenUsageDto;
  /** 来自 useCompaction hook 的压缩状态文案（如 "上次压缩: 2分钟前"） */
  compactionStatus?: string | null;
  /** 当前会话可见的子任务数 */
  subAgentsRunning?: number;
  /**
   * 可 @ 的 Agent 列表（仅供输入框 @ 补全；不参与发送路由决策）。
   * 缺省时不启用补全，输入 @ 行为与改动前一致。
   */
  agents?: readonly {
    agentId: string;
    name?: string | null;
    displayName?: string | null;
    isEnabled?: boolean;
    isFrozen?: boolean;
  }[];
  /** 本轮待附加技能（以 chip 展示在输入框上方；发送时转为文本）。 */
  pendingSkills?: { skillId: string; name: string }[];
  onPendingSkillsChange?: (skills: { skillId: string; name: string }[]) => void;
  /** 思考强度（受控）；未提供时回落到本地状态。 */
  reasoningEffort?: 'high' | 'max';
  onReasoningEffortChange?: (effort: 'high' | 'max') => void;
  /** 打开 ChatMain 持有的固定子代理运行检查器。 */
  onOpenSubAgentInspector?: () => void;
  /** 浏览器语音输入适配器；测试与后续 ASR Provider 接入可替换该适配器 */
  voiceInputAdapter?: BrowserVoiceInputAdapter;
  /** 浏览器语音输出适配器；测试与后续 TTS Provider 接入可替换该适配器 */
  voiceOutputAdapter?: BrowserVoiceOutputAdapter;
  /** 当前会话最新可朗读的助手回复文本。 */
  latestAssistantText?: string;
  /** 将本地语音输入状态投影到聊天运行时，例如头像/状态栏。 */
  onVoiceCaptureStatus?: (
    status: string,
    detail?: { sessionId?: string; error?: string },
  ) => void;
  /** 将本地语音输出状态投影到聊天运行时，例如头像/状态栏。 */
  onVoicePlaybackStatus?: (
    status: string,
    detail?: { deliveryId?: string; error?: string },
  ) => void;
  /** 浏览器摄像头输入适配器；测试与后续视频流 Provider 接入可替换该适配器 */
  cameraInputAdapter?: BrowserCameraInputAdapter;
    /** P1#4：权限模式（全局状态，经 ChatLayout → ChatMain 下传） */
  permissionMode?: PermissionMode;
  /** P1#4：权限模式变更回调 */
  onPermissionModeChange?: (mode: PermissionMode) => void;

}

const IntentConsole: React.FC<IntentConsoleProps> = ({
  canViewSystemDiagnostics = false,
  inputValue,
  onInputChange,
  onKeyDown,
  loading,
  interactionQueue = [],
  onUpdateQueuedInteraction,
  onDeleteQueuedInteraction,
    onSendQueuedInteractionNow,
  onSteerQueuedInteraction,
  onReorderQueuedInteraction,
  onStopAll,
  onSend,
  onSendWithMetadata,
  onStop,
  onSteerCurrent,
  onExport,
  onOpenDevDetails,
  disabled,
  tLimit,
  tUsed,
  tPct,
  status,
  activity,
  sessionId,
  cliDriver,
  cliModelId,
  supportsImageInput,
  cacheHitTokens,
  cacheMissTokens,
  cacheHitRate,
  balanceIndicator,
  turnTimings,
  latestUsage,
  compactionStatus,
  subAgentsRunning = 0,
  agents,
  pendingSkills,
  onPendingSkillsChange,
  reasoningEffort,
  onReasoningEffortChange,
  onOpenSubAgentInspector,
  voiceInputAdapter = createVoiceInputAdapter(),
  voiceOutputAdapter = defaultBrowserVoiceOutputAdapter,
  latestAssistantText,
  onVoiceCaptureStatus,
  onVoicePlaybackStatus,
  cameraInputAdapter = defaultBrowserCameraInputAdapter,
    workspaceId,
  dreamAgentId,
  permissionMode = 'auto',
  onPermissionModeChange = () => undefined,
}) => {
  const { styles } = useChatStyles();
  const textAreaRef = useRef<HTMLTextAreaElement>(null);
  /** 输入叶子组件句柄（草稿态/IME 守卫/命令面板已下沉，外部改写走 setValue） */
  const studio = useStudio();
  const mobile = useViewportMode() === 'mobile';
  const textInputRef = useRef<ComposerTextInputHandle | null>(null);

  /**
   * 原生外壳要求把文本插进输入框（工具区画布的「添加到对话」）。
   *
   * 追加而不是覆盖：用户可能已经在写，直接清掉会丢掉他的草稿。
   * 空文本已在信道层被过滤（见 composerInsert.ts），这里不再重复判空。
   * 插完给焦点，否则用户还得自己点一下才能继续打。
   */
  useEffect(() => {
    return subscribeComposerInsert((text) => {
      const current = textInputRef.current?.getValue() ?? '';
      const next = current.trim().length > 0 ? `${current}\n\n${text}` : text;
      textInputRef.current?.setValue(next);
      textInputRef.current?.focus();
    });
  }, []);

  /**
   * 技能选择 → 挂为 chip（用户定调 2026-09-23：展示为 chip，发送时才转文本）。
   * 状态提升到 ChatPage 而非本组件：Enter 发送逻辑在 ChatPage 的 handleSend，
   * 若状态停在本组件内，按 Enter 发送会丢掉技能、按发送按钮却带着技能。
   */
  const handleSelectSkill = useCallback(
    (skill: { skillId: string; name: string }) => {
      const next = [
        ...(pendingSkills ?? []).filter((s) => s.skillId !== skill.skillId),
        { skillId: skill.skillId, name: skill.name },
      ];
      onPendingSkillsChange?.(next);
      setShowComposerMenu(false);
      setShowSkillFlyout(false);
    },
    [pendingSkills, onPendingSkillsChange],
  );

  const handleRemoveSkill = useCallback(
    (skillId: string) => {
      onPendingSkillsChange?.(
        (pendingSkills ?? []).filter((s) => s.skillId !== skillId),
      );
    },
    [pendingSkills, onPendingSkillsChange],
  );
  const handleComposerSendRef = useRef<() => void>(() => undefined);
  /** `+` 动作菜单 Popover */
  const [showComposerMenu, setShowComposerMenu] = useState(false);
  /** 技能子面板（级联 flyout）：hover「技能」项时在右侧并排展开。 */
  const [showSkillFlyout, setShowSkillFlyout] = useState(false);
  /** 技能管理模态：在当前页弹窗复用 skill-management 的 SkillsTab，不整页跳转。 */
  const [showSkillManager, setShowSkillManager] = useState(false);
  /** 运行状态详情 Popover */

  const [contextHealth, setContextHealth] =
    useState<ContextHealthSnapshot | null>(null);
  const [contextHealthLoading, setContextHealthLoading] = useState(false);
  const [contextHealthError, setContextHealthError] = useState<string | null>(
    null,
  );
  const [cacheDiagnostics, setCacheDiagnostics] =
    useState<CacheDiagnosticsReport | null>(null);
  /** 摄像头视觉输入弹窗 */
  const [showCameraInput, setShowCameraInput] = useState(false);
  /** 输入交互模式：键盘保留传统 composer，语音进入独立会话工作台。 */
  const [interactionMode, setInteractionMode] = useState<'keyboard' | 'voice'>(
    'keyboard',
  );
  /**
   * Agent 执行偏好（思考强度）。必须由 chat 状态层托管：Enter 发送不经过本组件，
   * 状态留在这里就会「点发送按钮发 max、按 Enter 回落 high」。
   * 未接入状态层的宿主（内嵌面板 / 单测）仍回落到本地状态。
   */
  const [localExecutionMode, setLocalExecutionMode] = useState<'high' | 'max'>(
    'high',
  );
  const executionMode = reasoningEffort ?? localExecutionMode;
  const setExecutionMode = onReasoningEffortChange ?? setLocalExecutionMode;
  /** 已完成状态短暂显示后自动消失 */
  const [completedVisible, setCompletedVisible] = useState(false);
  /** Composer 输入容器焦点状态 */
  const [composerFocused, setComposerFocused] = useState(false);
  /** 输入是否有文本（叶子组件仅空↔非空翻转时上报；替代逐键 draftValue 门控） */
  const [composerHasText, setComposerHasText] = useState(
    inputValue.trim().length > 0,
  );
  /** 容器是否处于 active（focus 或 非空输入 或 正在录音） */
  const [recording, setRecording] = useState(false);
  const [recognizing, setRecognizing] = useState(false);
  const [voiceStarting, setVoiceStarting] = useState(false);
  const [voiceError, setVoiceError] = useState<string>();
  const [voiceMeter, setVoiceMeter] = useState({ level: 0, seconds: 0 });
  const voiceGeneration = useRef(0);
  const voiceHandleRef = useRef<BrowserVoiceInputHandle | null>(null);
  const voiceAutoModeRef = useRef(false);
  const voiceSendOnFinalRef = useRef(false);
  const voicePendingStopRef = useRef(false);
  const voiceSubmitRef = useRef<() => Promise<boolean>>(async () => false);
  const sendScopeRef = useRef(''); sendScopeRef.current = JSON.stringify([workspaceId, sessionId, studio?.tabs?.chatKey]);
  const [voiceSending, setVoiceSending] = useState(false);
  const voiceAbortRef = useRef<AbortController | null>(null);
  const voiceDraftRef = useRef<ReturnType<typeof createVoiceDraft> | null>(null);
  const voiceConfirmedRef = useRef('');
  const [voicePreview, setVoicePreview] = useState({ text: '', confirmed: '' });
  const [voiceNotice, setVoiceNotice] = useState<string>();
  /** 图片上传隐藏文件选择器 */
  const imageFileInputRef = useRef<HTMLInputElement>(null);
  /** 图片上传进行中 */
  const [imageUploading, setImageUploading] = useState(false);
  /** 等待用户确认发送的本地图片；选择、粘贴、拖拽都只进入这里。 */
  const draftScope = JSON.stringify([workspaceId, studio?.tabs?.chatKey || sessionId]);
  // 引用芯片按同一草稿范围保存：切换标签或对话不串用，发送成功后才清空。
  const referenceScope = studio?.referenceScope;
  const referenceItems: DraftReference[] =
    (referenceScope && studio?.references?.drafts[referenceScope]) || NO_REFERENCES;
  const referenceRef = useRef({ scope: referenceScope, items: referenceItems, studio });
  referenceRef.current = { scope: referenceScope, items: referenceItems, studio };
  const [pendingImages, setPendingImages, imageDrafts] = useScopedDraft<PendingComposerImage[]>(draftScope, []);
  const pendingImagesRef = useRef<PendingComposerImage[]>([]);
  /** 拖拽悬停高亮 */
  const [imageDragActive, setImageDragActive] = useState(false);
  const dragDepthRef = useRef(0);

  const contextRequestRef = useRef(0);
  const contextKey = JSON.stringify([workspaceId, sessionId, cliDriver, cliModelId]);
  const contextSessionRef = useRef(contextKey);
  contextSessionRef.current = contextKey;
  const [cliSnapshot, setCliSnapshot] = useState<{ key: string; usage: CliSessionUsage | null }>();
  const cliUsage = cliDriver && cliSnapshot?.key === contextKey ? cliSnapshot.usage : null;
  /**
   * 四个服务态信号（上下文服务 / 索引 / 后台记忆 / 模型服务）。
   * 基线值 = 全部「未知」：**没采到 ≠ 可用**（旧实现在这里硬编码 available/disabled）。
   */
  const [serviceSignals, setServiceSignals] = useState<RuntimeServiceSignals>(
    UNKNOWN_SERVICE_SIGNALS,
  );
  const refreshContextHealth = useCallback(async () => {
    if (!sessionId) return;
    const requestId = ++contextRequestRef.current;
    const isCurrent = () => requestId === contextRequestRef.current && contextSessionRef.current === contextKey;
    setContextHealthLoading(true);
    setContextHealthError(null);
    try {
      if (cliDriver) {
        if (!workspaceId) return;
        const usage = await getCliSessionUsage(workspaceId, sessionId);
        if (!isCurrent()) return;
        const matches = usage && (cliDriver === 'auto' || usage.driver === cliDriver) &&
          (!cliModelId || !usage.modelId || cliModelId === usage.modelId);
        setCliSnapshot({ key: contextKey, usage: matches ? usage : null });
        return;
      }
      const [
        contextResult,
        cacheResult,
        indexResult,
        subconsciousResult,
        providersResult,
      ] = await Promise.allSettled([
        getContextHealth(sessionId),
        getCacheDiagnostics(sessionId),
        canViewSystemDiagnostics ? getIndexStatus() : Promise.reject(),
        canViewSystemDiagnostics ? getSubconsciousDebugState() : Promise.reject(),
        canViewSystemDiagnostics ? listLlmProviders() : Promise.reject(),
      ]);

      if (!isCurrent()) return;
      if (contextResult.status === 'fulfilled') {
        setContextHealth(contextResult.value);
      } else {
        setContextHealth(null);
        // 409 context_window_unresolved 是「暂时解析不出窗口」的已知状态（如早期会话未绑定
        // Agent 实例），不是服务故障：保持 contextHealthError=null，让圆环以「未知/未配置」
        // 呈现，而不是降级成错误态（同时全局 toast 已在 getContextHealth 里关闭）。
        setContextHealthError(
          isContextWindowUnresolved(contextResult.reason)
            ? null
            : getRequestErrorMessage(contextResult.reason, '上下文窗口刷新失败'),
        );
      }

      if (cacheResult.status === 'fulfilled') {
        setCacheDiagnostics(cacheResult.value);
      }

      // 采不到 ⇒ unknown（映射规则见 serviceStatus.ts，逐条可单测）。
      setServiceSignals({
        contextService: deriveContextServiceStatus(contextResult),
        index: deriveIndexServiceStatus(indexResult),
        backgroundMemory: deriveBackgroundMemoryStatus(subconsciousResult),
        modelService: deriveModelServiceStatus(providersResult),
      });
    } catch (error) {
      if (!isCurrent()) return;
      if (cliDriver) {
        setContextHealthError('暂时无法读取用量');
        return;
      }
      setContextHealth(null);
      setContextHealthError(
        isContextWindowUnresolved(error)
          ? null
          : getRequestErrorMessage(error, '上下文窗口刷新失败'),
      );
      setServiceSignals(UNKNOWN_SERVICE_SIGNALS);
    } finally {
      if (isCurrent()) setContextHealthLoading(false);
    }
  }, [sessionId, workspaceId, cliDriver, cliModelId, contextKey, canViewSystemDiagnostics]);



  // 用户反馈（2026-09-19）：圆环始终显示「未配置」—— 原实现只在「运行状态详情」
  // 弹层打开时才拉 context-health，普通使用路径下 contextHealth 恒为 null，
  // 圆环因此拿不到任何数值。改为：会话切换即拉取；一轮结束后再刷新。
  useEffect(() => {
    setContextHealth(null);
    setContextHealthError(null);
    setContextHealthLoading(false);
    setCacheDiagnostics(null);
    setServiceSignals(UNKNOWN_SERVICE_SIGNALS);
    setCliSnapshot(undefined);
    void refreshContextHealth();
  }, [refreshContextHealth]);

  useEffect(() => {
    if (status !== 'completed') return;
    void refreshContextHealth();
  }, [status, refreshContextHealth]);
  // 任何压缩终态都要刷新一次上下文用量：压缩会改变上下文构成，而「一轮结束」不一定
  // 紧接着发生（压缩可以在空闲期完成）。旧实现只认「上次压缩：」前缀，于是 skipped
  // 终态不刷新 —— 实测事件序 16:46:12 durable full compact completed（73,627→5,894）
  // 后，16:46:17 warm-prefix 候选以 skipped 收尾，指示器就停在压缩前的数值，
  // 直到用户发出下一条消息、status 转为 completed 才更新。
  useEffect(() => {
    if (!compactionStatus) return;
    if (isCompactionInProgress(compactionStatus)) return;
    void refreshContextHealth();
  }, [compactionStatus, refreshContextHealth]);
  const voiceAdapterRef = useRef(voiceInputAdapter);
  voiceAdapterRef.current = voiceInputAdapter;
  const composerActive =
    composerFocused ||
    composerHasText ||
    pendingImages.length > 0 ||
    recording;
  const imageCapability = React.useMemo(
    () =>
      resolveAgentImageInputCapability({
        cliDriver,
        supportsImageInput,
      }),
    [cliDriver, supportsImageInput],
  );
  const cameraSupported = cameraInputAdapter.isSupported();
  const cameraEnabled = Boolean(
    imageCapability.supported &&
      cameraSupported &&
      workspaceId &&
      onSendWithMetadata &&
      !disabled &&
      !loading,
  );
  /** 图片上传可用条件：当前智能体支持图片 + 工作区 + 发送通道 + 非禁用/生成中 */
  const imageEnabled = Boolean(
    imageCapability.supported &&
      workspaceId &&
      onSendWithMetadata &&
      !disabled &&
      !loading,
  );
  const imageUnsupportedHint = imageCapability.supported
    ? undefined
    : imageCapability.unsupportedReason;
  const imageDisabledTip = imageUnsupportedHint;
  const cameraDisabledTip =
    imageUnsupportedHint ??
    (!cameraSupported ? '当前浏览器不支持摄像头输入' : undefined);

  useEffect(() => {
    if (!imageCapability.supported && showCameraInput) {
      setShowCameraInput(false);
    }
  }, [imageCapability.supported, showCameraInput]);
  const [moreOpen, setMoreOpen] = useState(false);
  const moreId = React.useId();
  const uiTestMode =
    typeof window !== 'undefined' &&
    new URLSearchParams(window.location.search).get('uiTest') === '1';

  // 当 status 变为 completed 时，短暂显示后自动隐藏
  React.useEffect(() => {
    if (status === 'completed') {
      setCompletedVisible(true);
      const timer = setTimeout(() => setCompletedVisible(false), 2000);
      return () => clearTimeout(timer);
    }
    if (
      status === 'thinking' ||
      status === 'tool_executing' ||
      status === 'streaming' ||
      status === 'error'
    ) {
      setCompletedVisible(false);
    }
    return undefined;
  }, [status]);

  React.useEffect(() => {
    if (composerFocused || composerHasText) {
      setCompletedVisible(false);
    }
  }, [composerFocused, composerHasText]);

  React.useEffect(() => {
    pendingImagesRef.current = Object.values(imageDrafts).flat();
  }, [imageDrafts]);

  React.useEffect(
    () => () => {
      pendingImagesRef.current.forEach((item) => {
        URL.revokeObjectURL(item.previewUrl);
      });
    },
    [],
  );

  // 输入/组合/命令面板键盘导航已下沉 ComposerTextInput 叶子组件（按键只重渲染叶子）。
  // IntentConsole 仅接收低频事件：focus 变化与 hasText 空↔非空翻转。
  const handleTextAreaFocusChange = useCallback((focused: boolean) => {
    setComposerFocused(focused);
  }, []);
  const handleHasTextChange = useCallback((hasText: boolean) => {
    setComposerHasText(hasText);
  }, []);
  /** Enter+待发图片：走图片上传发送流（叶子内消费按键）。 */
  const handleEnterWithImages = useCallback(() => {
    handleComposerSendRef.current();
  }, []);
  const handleFillUiTestGreeting = useCallback(() => {
    setCompletedVisible(false);
    textInputRef.current?.setValue('你好');
    requestAnimationFrame(() => textAreaRef.current?.focus());
  }, []);

  const handleCameraSend = useCallback(
    async (content: string, metadata: Record<string, string>) => {
      if (!onSendWithMetadata) return;
      await onSendWithMetadata(content, metadata);
      textInputRef.current?.setValue('');
    },
    [onSendWithMetadata],
  );

  // ── 图片暂存与发送（菜单选择 / 粘贴 / 拖拽共用）──
  const stageImageFiles = useCallback(
    (files: File[]) => {
      const images = files.filter((file) => file.type.startsWith('image/'));
      if (!imageCapability.supported) {
        if (images.length > 0) {
          const unsupportedTip =
            imageCapability.unsupportedReason ?? CLI_IMAGE_UNSUPPORTED_MESSAGE;
          message.warning(unsupportedTip);
        } else if (files.length > 0) {
          message.warning('已忽略非图片文件');
        }
        return;
      }

      if (images.length !== files.length) message.warning('已忽略非图片文件');
      if (images.length === 0) return;

      let acceptedImages = images;
      if (imageCapability.allowedMimeTypes) {
        acceptedImages = images.filter((file) =>
          isAllowedImageMimeType(file, imageCapability.allowedMimeTypes),
        );
        if (acceptedImages.length !== images.length) {
          const formatLabel =
            imageCapability.allowedFormatLabel ?? 'PNG / JPEG / WebP / GIF';
          message.warning(
            `当前仅支持 ${formatLabel} 格式图片，已忽略不支持的文件`,
          );
        }
        if (acceptedImages.length === 0) return;
      }

      const maxImages = imageCapability.maxImages;
      setPendingImages((current) => {
        const available = Math.max(0, maxImages - current.length);
        if (acceptedImages.length > available) {
          const limitNotice =
            available > 0
              ? `每轮最多发送 ${maxImages} 张图片，还可添加 ${available} 张。本批图片未添加，请分批选择；仍可发送文字消息。`
              : `每轮最多发送 ${maxImages} 张图片，已达到上限，请移除部分图片或分批发送。`;
          message.warning(limitNotice);
          return current;
        }
        return [
          ...current,
          ...acceptedImages.map((file) => ({
            id: `${Date.now()}-${Math.random().toString(36).slice(2)}`,
            file,
            previewUrl: URL.createObjectURL(file),
          })),
        ];
      });
    },
    [imageCapability, setPendingImages],
  );

  const handleRemovePendingImage = useCallback((id: string) => {
    setPendingImages((current) => {
      const removed = current.find((item) => item.id === id);
      if (removed) URL.revokeObjectURL(removed.previewUrl);
      return current.filter((item) => item.id !== id);
    });
  }, [setPendingImages]);

  const checkingRefs=useRef(false);
  const handleComposerSend = useCallback(async () => {
    if (voiceDraftRef.current || checkingRefs.current) return false;
    const refs=referenceRef.current;
    const currentDraft=textInputRef.current?.getValue()??inputValue;
    const originScope=sendScopeRef.current;
    const unchanged=()=>sendScopeRef.current===originScope &&
      refs.items===referenceRef.current.items && currentDraft===(textInputRef.current?.getValue()??inputValue);
    if(refs.items.length){
      checkingRefs.current=true;
      try{
        await checkReferences(refs.items);
        if(!unchanged()) return false;
      }catch(error){message.error(fileError(error));return false;}
      finally{checkingRefs.current=false;}
    }
    // 运行中鼠标与键盘语义一致：有草稿即走同一提交链（Agent 忙碌时由服务端排队）。
    // “停止”由独立的停止按钮承担，不再挪用发送按钮。
    if (pendingImages.length === 0) {
      if (disabled || imageUploading) return false;
      // The leaf owns the visible draft, including IME input that has not been
      // lifted yet. Pass one explicit snapshot instead of reading parent state.
      const draft = textInputRef.current?.getValue() ?? inputValue;
      if (!draft.trim() && !pendingSkills?.length) return false;
      const scope = sendScopeRef.current;
      const composed = composeMessage(draft, refs.items);
      // Clearing only the parent can be a no-op when its value is already empty.
      // Reset the leaf too, including its composition guard, before submission.
      textInputRef.current?.setValue('');
      try {
        const metadata = { reasoningEffort: executionMode, ...composed.metadata };
        if (onSendWithMetadata) await onSendWithMetadata(composed.content, metadata);
        else await onSend(composed.content, metadata);
        if (refs.scope) refs.studio?.references.consume(refs.scope,refs.items);
        return true;
      } catch (error) {
        if (sendScopeRef.current === scope) {
          const current = textInputRef.current?.getValue() ?? '';
          textInputRef.current?.setValue(!current ? draft : current === draft ? current : `${draft}\n${current}`);
          const failureText = getRequestErrorMessage(
            error,
            '发送失败，文字已保留在草稿中。',
          );
          message.error(failureText);
        }
        return false;
      }
    }
    if (!imageCapability.supported) {
      const unsupportedTip =
        imageCapability.unsupportedReason ?? CLI_IMAGE_UNSUPPORTED_MESSAGE;
      message.warning(unsupportedTip);
      return false;
    }
    if (!workspaceId || !onSendWithMetadata || disabled || imageUploading)
      return false;

    const origin = sendScopeRef.current;
    const draft = textInputRef.current?.getValue() ?? '';
    let clearedBeforeSubmit = false;
    setImageUploading(true);
    try {
      const uploaded = await Promise.all(
        pendingImages.map(async (item) => {
          const dimensions = await readImageDimensions(item.file);
          const uploadFile = await normalizeVisionArtifactFile(item.file);
          const artifact = await uploadVisionArtifact(workspaceId, uploadFile, {
            width: dimensions?.width,
            height: dimensions?.height,
            capturedAt: Date.now(),
          });
          return {
            artifactId: artifact.artifactId,
            fileName: item.file.name,
            mimeType: artifact.mimeType || item.file.type,
            width: artifact.width ?? dimensions?.width,
            height: artifact.height ?? dimensions?.height,
          };
        }),
      );
      // ADR-077：图片事实以 typed content parts 提交；metadata 只保留投影事实。
      if (sendScopeRef.current !== origin || (refs.items.length && !unchanged())) return false;
      const imageParts = uploaded.map((item) => ({
        type: 'image' as const,
        artifactId: item.artifactId,
        detail: 'original' as const,
      }));
      const metadata: Record<string, string> = {
        inputMode: 'image',
        imageCount: String(uploaded.length),
        reasoningEffort: executionMode,
      };
      // 允许“仅发图不打字”直接发送，不再塞入伪造默认文本。
      const composed = composeMessage(draft.trim(), refs.items);
      Object.assign(metadata, composed.metadata);
      const prompt = composed.content;
      textInputRef.current?.setValue('');
      clearedBeforeSubmit = true;
      await onSendWithMetadata(prompt, metadata, imageParts);
      if (refs.scope) refs.studio?.references.consume(refs.scope,refs.items);
      pendingImages.forEach((item) => {
        URL.revokeObjectURL(item.previewUrl);
      });
      setPendingImages([]);
      return true;
    } catch (err) {
      if (clearedBeforeSubmit && sendScopeRef.current === origin && draft) {
        const current = textInputRef.current?.getValue() ?? '';
        textInputRef.current?.setValue(
          !current ? draft : current === draft ? current : `${draft}\n${current}`,
        );
      }
      const failureText = getRequestErrorMessage(err, '图片上传失败');
      message.error(failureText);
      return false;
    } finally {
      setImageUploading(false);
    }
  }, [
    disabled,
    executionMode,
    imageCapability,
    imageUploading,
    inputValue,
    onSend,
    onSendWithMetadata,
    pendingImages,
    pendingSkills,
    setPendingImages,
    workspaceId,
  ]);
  voiceSubmitRef.current = handleComposerSend;
  handleComposerSendRef.current = () => {
    void handleComposerSend();
  };

  /** 运行中把当前草稿补充给正在执行的 Turn；受理与否的草稿处理由上层完成。 */
  const handleSteerFromDraft = useCallback(() => {
    if (voiceDraftRef.current) return;
    const draft = (textInputRef.current?.getValue() ?? '').trim();
    if (!draft || !onSteerCurrent) return;
    void Promise.resolve(onSteerCurrent(draft));
  }, [onSteerCurrent]);

  const handleOpenImagePicker = useCallback(() => {
    if (!imageCapability.supported) {
      const unsupportedTip =
        imageCapability.unsupportedReason ?? CLI_IMAGE_UNSUPPORTED_MESSAGE;
      message.warning(unsupportedTip);
      return;
    }
    imageFileInputRef.current?.click();
  }, [imageCapability]);

  const handleImageInputChange = useCallback(
    (e: React.ChangeEvent<HTMLInputElement>) => {
      const files = Array.from(e.target.files ?? []);
      // 重置 value，允许连续选择同一文件
      e.target.value = '';
      stageImageFiles(files);
    },
    [stageImageFiles],
  );

  /** 粘贴图片（Ctrl+V）：优先检测剪贴板中的图片文件 */
  const handlePasteImage = useCallback(
    (e: React.ClipboardEvent) => {
      const directFiles = Array.from(e.clipboardData?.files ?? []);
      const itemFiles =
        directFiles.length > 0
          ? directFiles
          : Array.from(e.clipboardData?.items ?? [])
              .filter((item) => item.kind === 'file')
              .map((item) => item.getAsFile())
              .filter((file): file is File => Boolean(file));
      const files = itemFiles.filter((file) => file.type.startsWith('image/'));
      if (files.length > 0) {
        e.preventDefault();
        stageImageFiles(files);
      }
    },
    [stageImageFiles],
  );

  // ── 拖拽图片 ──
  const handleDragEnter = useCallback(
    (e: React.DragEvent) => {
      if (!e.dataTransfer?.types?.includes('Files')) return;
      e.preventDefault();
      if (!imageCapability.supported) return;
      dragDepthRef.current += 1;
      setImageDragActive(true);
    },
    [imageCapability.supported],
  );

  const handleDragOver = useCallback((e: React.DragEvent) => {
    if (!e.dataTransfer?.types?.includes('Files')) return;
    e.preventDefault();
  }, []);

  const handleDragLeave = useCallback((e: React.DragEvent) => {
    if (!e.dataTransfer?.types?.includes('Files')) return;
    e.preventDefault();
    dragDepthRef.current = Math.max(0, dragDepthRef.current - 1);
    if (dragDepthRef.current === 0) setImageDragActive(false);
  }, []);

  const handleDrop = useCallback(
    (e: React.DragEvent) => {
      if (!e.dataTransfer?.types?.includes('Files')) return;
      e.preventDefault();
      dragDepthRef.current = 0;
      setImageDragActive(false);
      stageImageFiles(Array.from(e.dataTransfer.files ?? []));
    },
    [stageImageFiles],
  );

  const cancelVoice = useCallback((restore = true) => {
    voiceGeneration.current++;
    voiceAutoModeRef.current = false; voiceSendOnFinalRef.current = false; voicePendingStopRef.current = false;
    voiceAbortRef.current?.abort(); voiceAbortRef.current = null;
    voiceHandleRef.current?.cancel();
    voiceHandleRef.current = null;
    const draft = voiceDraftRef.current; voiceDraftRef.current = null;
    if (restore && draft) textInputRef.current?.setValue(draft.rollback(textInputRef.current?.getValue() ?? ''));
    setVoicePreview({ text: '', confirmed: '' });
    setVoiceSending(false);
    setRecording(false); setRecognizing(false); setVoiceStarting(false);
  }, []);
  useEffect(() => () => cancelVoice(false), [sessionId, workspaceId, cancelVoice]);

  const handleVoiceDraftInput = useCallback((value: string) => {
    onInputChange(value);
    if (voiceDraftRef.current?.observe(value)) {
      // Editing the live voice range takes ownership: keep the edit and stop automatic replacement.
      cancelVoice(false); setVoiceNotice('已保留手动编辑并停止录音。');
    }
  }, [onInputChange, cancelVoice]);

  // Completion is driven by the recognizer, never by a guessed delay.
  // 免按键模式：说完自动收尾发送（唤醒前的最小可用版本）
  const voiceSilenceStopRef = useRef(createSilenceStop());
  const voiceHandsFreeRef = useRef(false);

  const startVoice = useCallback(async (autoSend = false, handsFree = false) => {
    if (disabled || imageUploading || voiceDraftRef.current || voiceSending) return;
    voiceAutoModeRef.current = autoSend; voiceSendOnFinalRef.current = false; voicePendingStopRef.current = false;
    voiceHandsFreeRef.current = handsFree; voiceSilenceStopRef.current.reset(Date.now());
    const generation = ++voiceGeneration.current;
    const original = textInputRef.current?.getValue() ?? '';
    const caret = textAreaRef.current?.selectionStart ?? original.length;
    voiceDraftRef.current = createVoiceDraft(original, caret);
    voiceConfirmedRef.current = '';
    const abort = new AbortController(); voiceAbortRef.current = abort;
    const current = () => voiceGeneration.current === generation;
    setVoiceStarting(true); setVoiceError(undefined); setVoiceNotice(undefined);
    setVoicePreview({ text: '', confirmed: '' }); setVoiceMeter({ level: 0, seconds: 0 });
    try {
      const adapter = voiceAdapterRef.current;
      if (!adapter.isSupported()) {
        throw new Error('当前环境不支持录音，请检查麦克风权限或使用键盘输入。');
      }
      const handle = await adapter.start({
        onLevel: (level, seconds) => {
          if (!current()) return;
          setVoiceMeter({ level, seconds });
          if (!voiceHandsFreeRef.current) return;
          if (!voiceSilenceStopRef.current.push(Date.now(), level, seconds * 1000)) return;
          // 说完即收尾：与 finishVoice 同义，但此处定义更早，直接改标志避免依赖环。
          voiceHandsFreeRef.current = false;
          voiceSendOnFinalRef.current = voiceAutoModeRef.current;
          voicePendingStopRef.current = true;
          setRecording(false); setRecognizing(true);
          voiceHandleRef.current?.stop();
        },
        onTranscribing: () => { if (current()) { setRecording(false); setRecognizing(true); } },
        onTranscript: (text, confirmed) => {
          if (!current()) return;
          voiceConfirmedRef.current = confirmed;
          setVoicePreview({ text, confirmed });
          const value = textInputRef.current?.getValue() ?? '';
          const next = voiceDraftRef.current?.replace(value, text);
          if (next !== undefined) textInputRef.current?.setValue(next);
        },
        onFinalTranscript: (text: string) => {
          if (!current()) return;
          const send = voiceSendOnFinalRef.current && !!text.trim();
          voiceSendOnFinalRef.current = false; voicePendingStopRef.current = false;
          const value = textInputRef.current?.getValue() ?? '';
          const next = voiceDraftRef.current?.replace(value, text);
          voiceDraftRef.current = null;
          if (next !== undefined) textInputRef.current?.setValue(next);
          voiceGeneration.current++;
          const completedGeneration = voiceGeneration.current;
          voiceAbortRef.current = null;
          voiceHandleRef.current = null;
          setRecording(false); setRecognizing(false); setVoiceStarting(false);
          setVoicePreview({ text: '', confirmed: '' });
          if (!text.trim()) setVoiceError('没有识别到声音，请重新录音。');
          if (send) {
            setVoiceSending(true);
            void voiceSubmitRef.current().then(success => {
              if (!success && voiceGeneration.current === completedGeneration) setVoiceError('发送未成功，文字已保留在草稿中。');
            }).finally(() => { if (voiceGeneration.current === completedGeneration) setVoiceSending(false); });
          }
        },
        onError: (msg: string, confirmed?: string) => {
          if (!current()) return;
          const value = textInputRef.current?.getValue() ?? '';
          const next = voiceDraftRef.current?.replace(value, confirmed ?? voiceConfirmedRef.current);
          voiceDraftRef.current = null;
          if (next !== undefined) textInputRef.current?.setValue(next);
          setVoiceError(msg); cancelVoice(false);
        },
      }, abort.signal);
      if (!current()) { handle.cancel(); return; }
      voiceHandleRef.current = handle;
      setVoiceStarting(false);
      if (voicePendingStopRef.current) { setRecognizing(true); handle.stop(); }
      else setRecording(true);
    } catch (err) {
      if (current()) { setVoiceError(err instanceof Error ? err.message : '无法启动录音。'); cancelVoice(); }
    }
  }, [disabled, imageUploading, voiceSending, cancelVoice]);

  const finishVoice = useCallback(() => {
    if (!voiceDraftRef.current) return;
    voiceSendOnFinalRef.current = voiceAutoModeRef.current; voicePendingStopRef.current = true;
    setRecording(false); setRecognizing(true); voiceHandleRef.current?.stop();
  }, []);
  const handleToggleVoiceInput = useCallback(() => {
    if (recognizing || voiceStarting) { cancelVoice(); return; }
    if (recording) finishVoice(); else void startVoice(false);
  }, [recording, recognizing, voiceStarting, cancelVoice, finishVoice, startVoice]);
  const holdVoice = useHoldToTalk({
    ownsShortcut: () => {
      const surface = textAreaRef.current?.closest('[data-chat-surface]');
      return !surface || (surface.matches('[data-chat-surface="writable"]') &&
        !surface.closest('[hidden], [inert], [aria-hidden="true"]') &&
        document.activeElement?.closest('[data-chat-surface]') === surface);
    },
    blocked: disabled || imageUploading || recording || recognizing || voiceStarting || voiceSending,
    cancellable: recording || recognizing || voiceStarting,
    start: () => { void startVoice(true); }, finish: finishVoice, cancel: () => cancelVoice(),
    shortPress: () => setVoiceNotice('请按住说话，松开发送；也可按 Ctrl+Shift+Space。'),
  });

  /** 轻反馈带状态 */
  const refreshedContextPct = React.useMemo(() => {
    if (!contextHealth || contextHealth.effectiveWindowTokens <= 0)
      return undefined;
    const raw =
      contextHealth.usageRatio <= 1
        ? contextHealth.usageRatio * 100
        : contextHealth.usageRatio;
    return Math.max(0, Math.min(100, raw));
  }, [contextHealth]);

  const effectiveContextUsagePercentage =
    refreshedContextPct ?? (tLimit > 0 ? tPct : undefined);

  const displayStatusText = activity?.action ?? (
    status === 'completed' && !completedVisible ? '' : STATUS_LABEL[status]
  );

  /**
   * 窗口缓存诊断 → 「本请求窗口」口径的命中率。
   *
   * 后端契约是**无歧义的 0-1 比例**（`CacheDiagnosticsService` 用 `totalHit / totalEligible`，
   * `TokenUsageNormalizer` 同口径），所以这里**无条件 ×100**；
   * 旧实现写 `rate <= 1 ? rate * 100 : rate` 是在猜单位——一旦上游给出 1.0（=100%）
   * 或任何越界值，猜出来的口径就与真值不符（诊断报告 §5）。
   *
   * 同时把**口径与样本条数**一起带出去：窗口值与会话值（props `cacheHitRate`）是两个不同事实，
   * 不允许窗口值静默覆盖会话值而不标注。
   */
  const diagnosticsCache = React.useMemo(() => {
    const rate = cacheDiagnostics?.averageCacheHitRate;
    if (rate === undefined || rate === null || !Number.isFinite(rate))
      return undefined;
    const analyzed = cacheDiagnostics?.analyzedEventCount;
    return {
      rate: rate * 100,
      sampleCount:
        typeof analyzed === 'number' && Number.isFinite(analyzed)
          ? analyzed
          : undefined,
    };
  }, [cacheDiagnostics]);

  /** 组装运行摘要视图模型 */
  const runtimeSummary: ComposerRuntimeSummary = React.useMemo(
    () => ({
      status,
      statusLabel: displayStatusText,
      cacheHitRate: diagnosticsCache?.rate ?? cacheHitRate,
      cacheHitRateScope: diagnosticsCache
        ? 'windowed'
        : cacheHitRate !== undefined
          ? 'session'
          : undefined,
      cacheHitRateSampleCount: diagnosticsCache?.sampleCount,
      contextService: serviceSignals.contextService,
      index: serviceSignals.index,
      backgroundMemory: serviceSignals.backgroundMemory,
      modelService: serviceSignals.modelService,
      turnTimings,
      usage: latestUsage
        ? {
            promptTokens: latestUsage.promptTokens,
            completionTokens: latestUsage.completionTokens,
          }
        : undefined,
    }),
    [
      status,
      displayStatusText,
      diagnosticsCache,
      cacheHitRate,
      serviceSignals,
      turnTimings,
      latestUsage,
    ],
    );

  /** 空闲时发送，运行中排队，停止与中途补充各用独立入口。 */
  const hasComposerDraft = composerHasText || pendingImages.length > 0 || !!pendingSkills?.length;
  /** 图片走上传发送流程，只有文字可在当前步骤结束后补充。 */
  const canSteer = loading && Boolean(onSteerCurrent) && !pendingImages.length;
  const voiceBusy = recording || recognizing || voiceStarting || voiceSending;


  return (
    <div className={styles.composerAligner}>
    <div
      className={`${styles.composerSurface} ${recording ? styles.composerRecording : ''}`}
      data-active={composerActive && !loading ? 'true' : undefined}
      data-error={status === 'error' ? 'true' : undefined}
      data-image-drag={imageDragActive ? 'true' : undefined}
      onDragEnter={handleDragEnter}
      onDragOver={handleDragOver}
      onDragLeave={handleDragLeave}
      onDrop={handleDrop}
      data-testid="voice-composer"
      onPointerDown={(event) => {
        if (event.button === 1 && !(event.target as Element).closest('button, a, [role="button"]')) {
          event.preventDefault(); holdVoice.beginPointer(event);
        }
      }}
    >
      {/* 隐藏的图片文件选择器：由 `+` 菜单触发 */}
      <input
        ref={imageFileInputRef}
        type="file"
        accept={imageCapability.accept}
        multiple
        style={{ display: 'none' }}
        onChange={handleImageInputChange}
        aria-hidden="true"
        tabIndex={-1}
        data-testid="image-file-input"
      />

      {loading && (
        <ComposerProgress
          key={JSON.stringify([draftScope, sessionId, activity?.id, activity?.step ?? status])}
          activity={activity}
          fallback={STATUS_LABEL[status] || '正在连接'}
          disabled={disabled}
          onStop={onStop}
          onPrepareRetry={!hasComposerDraft && !voiceBusy && activity?.retryText?.trim()
            ? () => {
                const input = textInputRef.current;
                if (!activity.retryText || !input || input.getValue().trim()) return;
                onStop();
                input.setValue(activity.retryText);
                input.focus();
              }
            : undefined}
        />
      )}
      <MessageQueueDropdown
        interactionQueue={interactionQueue}
        loading={loading}
        onUpdateQueuedInteraction={onUpdateQueuedInteraction}
        onDeleteQueuedInteraction={onDeleteQueuedInteraction}
        onSendQueuedInteractionNow={onSendQueuedInteractionNow}
        onSteerQueuedInteraction={onSteerQueuedInteraction}
        onReorderQueuedInteraction={onReorderQueuedInteraction}
        onStopAll={onStopAll}
      />

      {pendingImages.length > 0 && (
        <section
          className={styles.composerImagePreviewList}
          data-testid="image-preview-list"
          aria-label={`待发送图片 ${pendingImages.length} 张`}
        >
          {pendingImages.map((item, index) => (
            <div
              key={item.id}
              className={styles.composerImagePreviewItem}
              data-testid="image-preview-item"
            >
              <img
                src={item.previewUrl}
                alt={`待发送图片 ${index + 1}: ${item.file.name}`}
                className={styles.composerImagePreview}
              />
              <button
                type="button"
                className={styles.composerImageRemoveButton}
                onClick={() => handleRemovePendingImage(item.id)}
                aria-label={`移除图片 ${item.file.name}`}
                disabled={imageUploading}
              >
                <DeleteOutlined />
              </button>
            </div>
          ))}
        </section>
      )}

      <div className={styles.composerCapsuleBody}>
        {referenceItems.length>0 && <StudioContextManager baseTokens={tUsed} limitTokens={tLimit}/>}
        {(pendingSkills?.length ?? 0) > 0 && (
          <div style={pendingSkillsRowStyle} data-testid="pending-skills">
            {(pendingSkills ?? []).map((s) => (
              <span
                key={s.skillId}
                style={skillChipStyle}
                title={s.skillId}
                data-testid={`pending-skill-${s.skillId}`}
              >
                <span>{s.name}</span>
                <button
                  type="button"
                  style={skillChipRemoveStyle}
                  onClick={() => handleRemoveSkill(s.skillId)}
                  aria-label={`移除技能 ${s.name}`}
                  data-testid={`pending-skill-remove-${s.skillId}`}
                >
                  ×
                </button>
              </span>
            ))}
          </div>
        )}
        {(recording || recognizing || voiceStarting || voiceSending || voiceError || voiceNotice) && (
          <div style={{ display: 'flex', alignItems: 'center', gap: 10, padding: '8px 12px', marginBottom: 6, borderRadius: 10, background: 'var(--pudding-bg-secondary, rgba(120,120,150,.06))', fontSize: 12 }}>
            {voiceError ? <><span role="alert" style={{ color: '#cf1322', flex: 1 }}>{voiceError}</span><button type="button" onClick={handleToggleVoiceInput}>重试录音</button></> : <>
              <span role="status" style={{ flex: 1 }}>{voiceNotice || (voiceSending ? '正在发送语音文字…' : recognizing ? (voiceSendOnFinalRef.current ? '正在确认最后文字，随后自动发送…' : '录音已停止，正在确认最后文字…') : recording ? `${voiceAutoModeRef.current ? '松开发送 · Esc / 右键取消' : '边录边转写'} · ${Math.floor(voiceMeter.seconds)} / 120 秒` : (voiceAutoModeRef.current ? '正在启动录音，松开后将自动发送' : '正在启动录音…'))}</span>
              {recording && <meter min={0} max={1} value={voiceMeter.level} aria-label="麦克风音量" style={{ width: 70 }} />}
              {recording && !voiceAutoModeRef.current && <button type="button" onClick={handleToggleVoiceInput} aria-label="停止录音并保留文字">停止并保留</button>}
              {!voiceNotice && !voiceSending && <button type="button" onClick={() => cancelVoice()} aria-label="取消录音">取消本次</button>}
            </>}
          </div>
        )}
        {voicePreview.text && <div data-testid="voice-live-preview" aria-live="polite" style={{ padding: '0 20px 10px', fontSize: 12, color: '#52647d', overflowWrap: 'anywhere', maxHeight: 80, overflowY: 'auto' }}>
          <span>{voicePreview.confirmed.length} 字已确认{voicePreview.text !== voicePreview.confirmed ? ' · 当前句仍在识别' : ''}： </span>{voicePreview.text}
        </div>}
        <div className={styles.composerInputRow}>
        <ComposerTextInput
          compact={mobile}
          key={draftScope}
          ref={textInputRef}
          inputValue={inputValue}
          onInputChange={handleVoiceDraftInput}
          onKeyDown={(event) => {
            if (recording || recognizing || voiceStarting) {
              if (event.key === 'Escape') { event.preventDefault(); cancelVoice(); return; }
              if (event.key === 'Enter' && !event.shiftKey) { event.preventDefault(); if (recording) void handleToggleVoiceInput(); return; }
            }
            onKeyDown(event);
          }}
          onFocusChange={handleTextAreaFocusChange}
          onCompositionBegin={() => {
            if (voiceDraftRef.current) { cancelVoice(false); setVoiceNotice('已保留草稿并停止录音，可继续输入。'); }
          }}
          onHasTextChange={handleHasTextChange}
          onEnterWithImages={recording || recognizing || voiceStarting ? () => { if (recording) void handleToggleVoiceInput(); } : handleEnterWithImages}
          hasPendingImages={pendingImages.length > 0}
          placeholder={
            loading
              ? '继续输入消息…'
              : mobile ? '输入消息…' : '输入消息，@ 指定智能体，/ 使用指令…'
          }
          disabled={disabled}
          className={styles.composerTextarea}
          onPaste={handlePasteImage}
          textareaRef={textAreaRef}
          mentionAgents={agents}
        />

        {!mobile && loading && !voiceBusy && (
          <div className={styles.composerSendHint}>
            <span>Enter 排队等待，本轮结束后发送</span>
            {canSteer && <span>Ctrl/Cmd+Enter 中途补充，当前步骤结束后交给本轮</span>}
          </div>
        )}
        <fieldset aria-label="常用操作" className={styles.composerToolbar}>
          <div className={`${styles.composerToolbarLeft} ps-compose-left`}>
            <Popover
              content={
                <div
                  style={mobile ? undefined : composerMenuRowStyle}
                  className={mobile ? styles.composerMobileMenu : undefined}
                  onMouseLeave={mobile ? undefined : () => setShowSkillFlyout(false)}
                >
                  {mobile && !showSkillFlyout && (
                    <>
                      {studio && (
                        <button type="button" className={styles.composerMenuItem}
                          disabled={disabled || !agents?.length || voiceBusy}
                          onClick={() => { setShowComposerMenu(false); textInputRef.current?.mention(); }}>
                          @ 提及智能体
                        </button>
                      )}
                      <button type="button" className={styles.composerMenuItem}
                        onClick={() => { setShowComposerMenu(false); setMoreOpen(!moreOpen); }}>
                        {moreOpen ? '收起更多' : '更多设置'}
                      </button>
                      {canSteer && composerHasText && (
                        <button type="button" className={styles.composerMenuItem}
                          disabled={disabled || voiceBusy || imageUploading}
                          onClick={() => { setShowComposerMenu(false); handleSteerFromDraft(); }}>
                          中途补充
                        </button>
                      )}
                      <button type="button" className={styles.composerMenuItem}
                        disabled={disabled || voiceBusy}
                        onClick={() => { setShowComposerMenu(false); void startVoice(true, true); }}>
                        免按键（说完自动发送）
                      </button>
                    </>
                  )}
                  {(!mobile || !showSkillFlyout) && <ComposerActionMenu
                    onExport={onExport}
                    onOpenSkills={() => setShowSkillFlyout(true)}
                    onHoverSkills={mobile ? undefined : () => setShowSkillFlyout(true)}
                    skillsActive={showSkillFlyout}
                    onOpenCamera={() => setShowCameraInput(true)}
                    cameraEnabled={cameraEnabled}
                    cameraDisabledTip={cameraDisabledTip}
                    onOpenImage={handleOpenImagePicker}
                    imageEnabled={imageEnabled}
                    imageDisabledTip={imageDisabledTip}
                    imageUnsupportedHint={imageUnsupportedHint}
                    onClose={() => setShowComposerMenu(false)}
                  />}
                  {showSkillFlyout && (
                    <div style={mobile ? undefined : composerSkillFlyoutStyle}>
                      {mobile && (
                        <button type="button" className={styles.composerMenuItem} onClick={() => setShowSkillFlyout(false)}>
                          返回输入菜单
                        </button>
                      )}
                      <React.Suspense fallback={null}>
                        <SkillPalette
                          open
                          onSelect={handleSelectSkill}
                          onManageSkills={() => {
                            setShowComposerMenu(false);
                            setShowSkillFlyout(false);
                            setShowSkillManager(true);
                          }}
                          selectedSkillIds={(pendingSkills ?? []).map(
                            (s) => s.skillId,
                          )}
                        />
                      </React.Suspense>
                    </div>
                  )}
                </div>
              }
              trigger="click"
              getPopupContainer={mobile ? () => document.body : undefined}
              open={showComposerMenu}
              onOpenChange={(next) => {
                setShowComposerMenu(next);
                if (!next) setShowSkillFlyout(false);
              }}
              placement="topLeft"
            >
              <button
                type="button"
                className={styles.composerToolbarButton}
                aria-label="打开输入动作菜单"
                data-testid="composer-menu"
              >
                <PlusOutlined />
              </button>
            </Popover>
            {!mobile && studio && (
              <button type="button" className={styles.composerToolbarButton} aria-label="提及智能体" title="提及智能体"
                disabled={disabled || !agents?.length || recording || recognizing} onClick={() => textInputRef.current?.mention()}>@</button>
            )}
            {!mobile && <button
              type="button"
              className={styles.composerPreferenceButton}
              aria-expanded={moreOpen}
              aria-controls={moreOpen ? moreId : undefined}
              onClick={() => setMoreOpen((open) => !open)}
            >
              更多 <DownOutlined aria-hidden rotate={moreOpen ? 180 : 0} />
            </button>}
            {/* 「管理技能」在当前页弹模态，不用 <a href> —— 那会整页跳转到
                /admin/skill-management，丢掉会话现场。SkillsTab 按需加载。 */}
            <Modal
              open={showSkillManager}
              onCancel={() => setShowSkillManager(false)}
              footer={null}
              title="技能管理"
              width="min(1100px, 92vw)"
              styles={{
                body: {
                  // SkillsTab 原本是整页 Tab 内容，Modal 内容区默认不滚动：
                  // 不限定高度时长列表会把弹窗顶出视口，底部操作点不到。
                  maxHeight: '68vh',
                  overflow: 'auto',
                  padding: '0 4px',
                },
              }}
            >
              {showSkillManager && (
                <React.Suspense
                  fallback={
                    <div
                      style={{ padding: 32, textAlign: 'center', fontSize: 13 }}
                    >
                      正在加载技能管理…
                    </div>
                  }
                >
                  <SkillsTabLazy />
                </React.Suspense>
              )}
            </Modal>
            {!mobile && uiTestMode && (
              <button
                type="button"
                className={styles.composerUiTestButton}
                onClick={handleFillUiTestGreeting}
                aria-label="填入测试问候"
                data-testid="composer-ui-test-greeting"
              >
                测试问候
              </button>
            )}
          </div>

          <div
            className={styles.composerToolbarRight}
            data-testid="composer-action-area"
          >
            <Tooltip title={mobile ? null : '按住说话，松开发送；Ctrl+Shift+Space / 输入区鼠标中键；Esc 或右键取消'}>
              <button
                type="button"
                className={styles.composerToolbarButton}
                aria-label={mobile
                  ? recording ? '完成录音' : recognizing || voiceStarting ? '取消语音输入' : '语音转文字'
                  : recording && !voiceAutoModeRef.current ? '完成录音' : '按住说话，松开发送'}
                onPointerDown={mobile ? undefined : (event) => { if (event.button === 0) holdVoice.beginPointer(event); }}
                onClick={(event) => { if (mobile || event.detail === 0) handleToggleVoiceInput(); }}
                disabled={disabled || voiceSending}
                style={mobile ? undefined :
                  { width: 'auto', padding: '0 12px', gap: 6, touchAction: 'none', userSelect: 'none', ...(recording ? { color: '#8b5cf6', animation: 'pulse 1s infinite' } : {}) }
                }
              >
                {recording ? (
                  <StopOutlined />
                ) : recognizing || voiceStarting ? (
                  <LoadingOutlined spin />
                ) : (
                  <AudioOutlined />
                )}
                {!mobile && <span>{voiceSending ? '发送中' : recognizing ? '确认中' : holdVoice.held ? '松开发送' : '按住说话'}</span>}
              </button>
            </Tooltip>
            {!mobile && <Dropdown trigger={['click']} menu={{ items: [{ key: 'draft', label: '转写到草稿（修改后发送）' }, { key: 'handsFree', label: '免按键（说完自动发送）' }], onClick: ({ key }) => { void startVoice(key === 'handsFree', key === 'handsFree'); } }}>
              <button type="button" className={styles.composerToolbarButton} aria-label="语音输入选项" disabled={disabled || recording || recognizing || voiceStarting || voiceSending}><DownOutlined /></button>
            </Dropdown>}
            {loading && (
              <Tooltip title="停止当前执行；已排队消息不受影响">
                <button
                  type="button"
                  className={styles.composerStopButton}
                  onClick={onStop}
                  disabled={disabled}
                  data-testid="chat-stop"
                  aria-label="停止当前执行"
                >
                  <StopOutlined />
                </button>
              </Tooltip>
            )}
            {!mobile && canSteer && composerHasText && (
              <button
                type="button"
                className={styles.composerPreferenceButton}
                disabled={disabled || voiceBusy || imageUploading}
                onClick={handleSteerFromDraft}
              >
                <ThunderboltOutlined aria-hidden />中途补充
              </button>
            )}
            <Tooltip
              title={
                imageUploading
                  ? '图片上传中…'
                  : loading
                    ? hasComposerDraft
                      ? '排队等待，本轮结束后发送（Enter）'
                      : '输入内容后可加入队列'
                    : '发送'
              }
            >
              <button
                type="button"
                data-chat-send=""
                className={styles.composerSendButton}
                data-queued={!mobile && loading && hasComposerDraft ? 'true' : undefined}
                onClick={() => void handleComposerSend()}
                disabled={
                  !hasComposerDraft || disabled || imageUploading || recording || recognizing || voiceStarting || voiceSending
                }
                data-testid="chat-send"
                aria-label={
                  loading && hasComposerDraft ? '排队等待' : '发送'
                }
              >
                {imageUploading ? (
                  <LoadingOutlined spin />
                ) : (
                  <ArrowUpOutlined />
                )}
                {!mobile && loading && hasComposerDraft && <span>排队等待</span>}
              </button>
            </Tooltip>
          </div>
        </fieldset>
        </div>
        {moreOpen && (
          <fieldset id={moreId} aria-label="更多操作" className={styles.composerMore}>
            {mobile && (
              <button type="button" className={styles.composerPreferenceButton} onClick={() => setMoreOpen(false)}>
                收起更多
              </button>
            )}
            <React.Suspense fallback={<span role="status">正在加载更多操作…</span>}>
              <ComposerMore
                onWorkflow={studio ? () => { setMoreOpen(false); studio.open('launch'); } : undefined}
                executionMode={executionMode}
                setExecutionMode={setExecutionMode}
                permissionMode={permissionMode}
                onPermissionModeChange={onPermissionModeChange}
                disabled={disabled || loading}
                workspaceId={workspaceId}
                dreamAgentId={dreamAgentId}
                sessionId={sessionId}
                balanceIndicator={balanceIndicator}
                summary={cliDriver ? undefined : runtimeSummary}
                ring={{
                  ...(cliDriver ? {
                    cliUsage,
                    tLimit: cliUsage?.contextUsedTokens != null ? cliUsage.contextWindowTokens ?? 0 : 0,
                    tUsed: cliUsage?.contextUsedTokens ?? 0,
                    tPct: 0,
                    tMessageCount: sessionId ? undefined : 0,
                    usageRecordedAt: cliUsage?.recordedAt,
                    usageConfidence: cliUsage?.contextSource === 'cli' && !cliUsage.windowEstimated ? 'provider_reported' : 'estimated',
                  } : {
                    tLimit: contextHealth?.contextWindowTokens ?? tLimit,
                    tUsed: contextHealth?.usedTokens ?? tUsed,
                    tPct: effectiveContextUsagePercentage ?? 0,
                    tEffective: contextHealth?.effectiveWindowTokens,
                    display: contextHealth?.display,
                    tUnavailableReason: toInputUnavailableReason(contextHealth?.effectiveWindowSource),
                    tBreakdown: contextHealth ? {
                      systemPrompt: contextHealth.systemPromptTokens ?? 0,
                      toolDefinitions: contextHealth.toolDefinitionTokens ?? 0,
                      compactionSummary: contextHealth.compactionSummaryTokens ?? 0,
                      conversation: contextHealth.conversationTokens ?? 0,
                      reasoning: contextHealth.reasoningTokens ?? 0,
                      toolResults: contextHealth.toolResultTokens ?? 0,
                    } : undefined,
                    usageRecordedAt: contextHealth?.usageRecordedAtUtc,
                    usageSource: contextHealth?.usageSource,
                    usageConfidence: contextHealth?.usageConfidence,
                    measuredPromptTokens: contextHealth?.lastMeasuredPromptTokens,
                    measuredRawTokens: contextHealth?.lastMeasuredRawEstimatedTokens,
                    tMessageCount: contextHealth?.messageCount,
                    compactionStatus,
                  }),
                  onOpenChange: (open) => {
                    if (open) void refreshContextHealth();
                  },
                  error: contextHealthError,
                  subAgentsRunning,
                  onOpenSubAgents: onOpenSubAgentInspector,
                  loading: contextHealthLoading,
                  onRetry: sessionId ? refreshContextHealth : undefined,
                  onOpenDevDetails,
                }}
              />
            </React.Suspense>
          </fieldset>
        )}
      </div>

      {showCameraInput && (
        <React.Suspense fallback={null}>
          <CameraInputModal
            open
            workspaceId={workspaceId}
            disabled={disabled || loading}
            initialPrompt={textInputRef.current?.getValue() ?? ''}
            cameraInputAdapter={cameraInputAdapter}
            onCancel={() => setShowCameraInput(false)}
            onSend={handleCameraSend}
          />
        </React.Suspense>
      )}
    </div>
    </div>
  );
};

export default IntentConsole;
