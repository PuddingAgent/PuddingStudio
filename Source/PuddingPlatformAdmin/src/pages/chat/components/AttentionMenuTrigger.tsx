import { BellOutlined, MutedOutlined } from '@ant-design/icons';
import { Button, Popover, Spin, Tooltip } from 'antd';
import React, { useState } from 'react';
import {
  ATTENTION_LEVEL_META,
  isTemporarilyMuted,
} from '@/utils/attentionCenter';
import { useAttentionPreferences } from '../hooks/useAttentionPreferences';

const AttentionSettingsPopover =
  process.env.NODE_ENV === 'test'
    ? (require('./AttentionSettingsPopover')
        .default as typeof import('./AttentionSettingsPopover').default)
    : React.lazy(() => import('./AttentionSettingsPopover'));

export interface AttentionMenuTriggerProps {
  workspaceId?: string;
  sessionId?: string | null;
  enabled?: boolean;
}

export const AttentionMenuTrigger: React.FC<AttentionMenuTriggerProps> = ({
  workspaceId,
  sessionId,
  enabled,
}) => {
  const [open, setOpen] = useState(false);
  const { preferences, saving, updatePreferences } = useAttentionPreferences({
    workspaceId,
    sessionId,
    enabled,
  });

  const muted =
    preferences.level === 'muted' || isTemporarilyMuted(preferences);
  const meta = ATTENTION_LEVEL_META[preferences.level];

  return (
    <Popover
      trigger="click"
      placement="bottomRight"
      open={open}
      onOpenChange={setOpen}
      destroyOnHidden
      content={
        <React.Suspense fallback={<Spin size="small" />}>
          <AttentionSettingsPopover
            preferences={preferences}
            saving={saving}
            onChange={updatePreferences}
          />
        </React.Suspense>
      }
    >
      <Tooltip title={`提醒级别：${muted && preferences.level !== 'muted' ? '已静音 1 小时' : meta.label}`}>
        <Button
          type="text"
          size="small"
          icon={muted ? <MutedOutlined /> : <BellOutlined />}
          aria-label={`提醒设置（${meta.shortLabel}）`}
          data-testid="chat-attention-trigger"
        />
      </Tooltip>
    </Popover>
  );
};

export default AttentionMenuTrigger;
