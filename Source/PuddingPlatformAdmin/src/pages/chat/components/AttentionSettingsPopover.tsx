import {
  BellOutlined,
  ClockCircleOutlined,
  MutedOutlined,
} from '@ant-design/icons';
import {
  Alert,
  Button,
  Divider,
  Flex,
  Input,
  Radio,
  Space,
  Switch,
  Tag,
  Typography,
} from 'antd';
import React, { useState } from 'react';
import type {
  AttentionLevel,
  AttentionPreferencesDto,
} from '@/services/mobileApi';
import {
  ATTENTION_LEVEL_META,
  getDesktopNotificationPermission,
  isTemporarilyMuted,
  requestDesktopNotificationPermission,
} from '@/utils/attentionCenter';

const { Text } = Typography;

export interface AttentionSettingsPopoverProps {
  preferences: AttentionPreferencesDto;
  saving?: boolean;
  onChange: (patch: Partial<AttentionPreferencesDto>) => Promise<void> | void;
}

const LEVELS: AttentionLevel[] = ['muted', 'attention_only', 'smart', 'verbose'];

const AttentionSettingsPopover: React.FC<AttentionSettingsPopoverProps> = ({
  preferences,
  saving,
  onChange,
}) => {
  const [permission, setPermission] = useState(() =>
    getDesktopNotificationPermission(),
  );
  const mutedNow = isTemporarilyMuted(preferences);
  const quiet = preferences.quietHours ?? {
    enabled: false,
    start: '22:00',
    end: '08:30',
  };

  const handleLevelChange = async (level: AttentionLevel) => {
    await onChange({ level });
    if (level !== 'muted' && permission === 'default') {
      const result = await requestDesktopNotificationPermission();
      setPermission(result);
    }
  };

  const handleToggleMuteOneHour = async () => {
    if (mutedNow) {
      await onChange({ mutedUntilUtc: null });
    } else {
      const until = new Date(Date.now() + 60 * 60 * 1000).toISOString();
      await onChange({ mutedUntilUtc: until });
    }
  };

  const handleRequestPermission = async () => {
    const next = await requestDesktopNotificationPermission();
    setPermission(next);
  };

  return (
    <div
      style={{ width: 320, maxWidth: '82vw' }}
      data-testid="attention-settings-popover"
    >
      <Flex align="center" justify="space-between" style={{ marginBottom: 10 }}>
        <Space size={6}>
          {preferences.level === 'muted' || mutedNow ? (
            <MutedOutlined />
          ) : (
            <BellOutlined />
          )}
          <Text strong>提醒级别与防打扰</Text>
        </Space>
        {saving && <Tag color="processing">同步中</Tag>}
      </Flex>

      <Radio.Group
        value={preferences.level}
        onChange={(e) => void handleLevelChange(e.target.value as AttentionLevel)}
        style={{ width: '100%' }}
      >
        <Flex vertical gap={8}>
          {LEVELS.map((level) => {
            const meta = ATTENTION_LEVEL_META[level];
            return (
              <Radio
                key={level}
                value={level}
                data-testid={`attention-level-${level}`}
                style={{ alignItems: 'flex-start', whiteSpace: 'normal' }}
              >
                <div style={{ lineHeight: 1.4 }}>
                  <Text strong={preferences.level === level}>{meta.label}</Text>
                  <div style={{ fontSize: 12, opacity: 0.72 }}>
                    {meta.description}
                  </div>
                </div>
              </Radio>
            );
          })}
        </Flex>
      </Radio.Group>

      {preferences.level !== 'muted' && permission === 'default' && (
        <Alert
          type="info"
          showIcon
          style={{ marginTop: 10 }}
          message="尚未开启浏览器桌面通知"
          action={
            <Button
              size="small"
              type="primary"
              onClick={() => void handleRequestPermission()}
              data-testid="attention-request-permission-btn"
            >
              开启提醒
            </Button>
          }
        />
      )}

      {preferences.level !== 'muted' && permission === 'denied' && (
        <Alert
          type="warning"
          showIcon
          style={{ marginTop: 10 }}
          message="浏览器已禁止桌面通知，请在地址栏权限设置中放行。"
        />
      )}

      <Divider style={{ margin: '12px 0' }} />

      <Flex align="center" justify="space-between" gap={8}>
        <Space size={6}>
          <ClockCircleOutlined />
          <Text style={{ fontSize: 13 }}>
            {mutedNow ? '已暂停提醒（1 小时）' : '临时暂停全部提醒'}
          </Text>
        </Space>
        <Button
          size="small"
          type={mutedNow ? 'primary' : 'default'}
          onClick={() => void handleToggleMuteOneHour()}
          data-testid="attention-mute-1h-btn"
        >
          {mutedNow ? '立即恢复' : '静音 1 小时'}
        </Button>
      </Flex>

      <Divider style={{ margin: '12px 0' }} />

      <Flex vertical gap={8}>
        <Flex align="center" justify="space-between">
          <Text style={{ fontSize: 13 }}>免打扰时段</Text>
          <Switch
            size="small"
            checked={quiet.enabled}
            onChange={(checked) =>
              void onChange({ quietHours: { ...quiet, enabled: checked } })
            }
            data-testid="attention-quiet-hours-switch"
          />
        </Flex>
        {quiet.enabled && (
          <Flex align="center" gap={8}>
            <Input
              size="small"
              type="time"
              value={quiet.start}
              aria-label="免打扰开始时间"
              onChange={(e) =>
                void onChange({
                  quietHours: { ...quiet, start: e.target.value || '22:00' },
                })
              }
            />
            <Text type="secondary">至</Text>
            <Input
              size="small"
              type="time"
              value={quiet.end}
              aria-label="免打扰结束时间"
              onChange={(e) =>
                void onChange({
                  quietHours: { ...quiet, end: e.target.value || '08:30' },
                })
              }
            />
          </Flex>
        )}
      </Flex>
    </div>
  );
};

export default AttentionSettingsPopover;
