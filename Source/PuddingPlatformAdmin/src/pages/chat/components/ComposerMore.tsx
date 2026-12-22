import { ApartmentOutlined, DownOutlined } from '@ant-design/icons';
import { Popover } from 'antd';
import React from 'react';
import { useChatStyles } from '../styles';
import type { PermissionMode } from '../types/chatStateTypes';
import AutoDreamStatus from './AutoDreamStatus';
import ComposerStatusDetails, {
  type ComposerRuntimeSummary,
} from './ComposerStatusDetails';
import ContextUsageRing, {
  type ContextUsageRingProps,
} from './ContextUsageRing';
import PermissionModeSelector from './PermissionModeSelector';

interface Props {
  onWorkflow?: () => void;
  executionMode: 'high' | 'max';
  setExecutionMode: (mode: 'high' | 'max') => void;
  permissionMode: PermissionMode;
  onPermissionModeChange: (mode: PermissionMode) => void;
  disabled: boolean;
  workspaceId?: string;
  dreamAgentId?: string;
  sessionId?: string | null;
  balanceIndicator?: React.ReactNode;
  summary?: ComposerRuntimeSummary;
  ring: ContextUsageRingProps;
}

export default function ComposerMore({
  onWorkflow,
  executionMode,
  setExecutionMode,
  permissionMode,
  onPermissionModeChange,
  disabled,
  workspaceId,
  dreamAgentId,
  sessionId,
  balanceIndicator,
  summary,
  ring,
}: Props) {
  const { styles } = useChatStyles();
  const executionModeLabel = executionMode === 'max' ? '极致' : '深入';
  return (
    <>
      <fieldset className={styles.composerToolbarStatus} aria-label="执行设置">
        {onWorkflow && (
          <button
            type="button"
            className={styles.composerPreferenceButton}
            onClick={onWorkflow}
          >
            <ApartmentOutlined aria-hidden />
            运行工作流
          </button>
        )}
        <Popover
          trigger="click"
          placement="topLeft"
          content={
            <div className={styles.composerPreferenceMenu}>
              {(['high', 'max'] as const).map((mode) => (
                <button
                  key={mode}
                  type="button"
                  className={styles.composerPreferenceItem}
                  data-active={executionMode === mode ? 'true' : undefined}
                  onClick={() => setExecutionMode(mode)}
                >
                  {mode === 'max' ? '极致' : '深入'}
                </button>
              ))}
            </div>
          }
        >
          <button
            type="button"
            className={styles.composerPreferenceButton}
            aria-label={`执行偏好：${executionModeLabel}`}
          >
            <span className={styles.composerControlPrefix}>执行偏好：</span>
            <span>{executionModeLabel}</span>
            <DownOutlined />
          </button>
        </Popover>
        <PermissionModeSelector
          value={permissionMode}
          onChange={onPermissionModeChange}
          disabled={disabled}
        />
      </fieldset>
      <fieldset
        className={styles.composerToolbarStatus}
        aria-label="用量与诊断"
      >
        <span>用量与诊断</span>
        {balanceIndicator}
        {workspaceId && dreamAgentId && (
          <AutoDreamStatus
            workspaceId={workspaceId}
            agentId={dreamAgentId}
            sessionId={sessionId}
            className={styles.composerToolbarButton}
          />
        )}
        <ContextUsageRing
          {...ring}
          runtimeDetails={
            summary && <ComposerStatusDetails summary={summary} />
          }
        />
      </fieldset>
    </>
  );
}
