import {
  BellOutlined,
  ClockCircleOutlined,
  MutedOutlined,
  PlayCircleOutlined,
} from '@ant-design/icons';
import {
  Alert,
  Button,
  Divider,
  Flex,
  Input,
  Radio,
  Select,
  Slider,
  Space,
  Switch,
  Tag,
  Typography,
} from 'antd';
import * as React from 'react';
import type { AttentionLevel } from '@/services/mobileApi';
import {
  ATTENTION_LEVEL_META,
  type AttentionPreferences,
  getDesktopNotificationPermission,
  isTemporarilyMuted,
  requestDesktopNotificationPermission,
} from '@/utils/attentionCenter';
import {
  previewNotificationSound,
  type SceneSound,
  type SoundScene,
} from '@/utils/notificationSound';

const { Text } = Typography;

export interface AttentionSettingsPopoverProps {
  preferences: AttentionPreferences;
  saving?: boolean;
  onChange: (patch: Partial<AttentionPreferences>) => Promise<void> | void;
}

const LEVELS: AttentionLevel[] = [
  'muted',
  'attention_only',
  'smart',
  'verbose',
];
const SCENES = [
  { key: 'completion', label: '任务完成' },
  { key: 'attention', label: '需要我' },
] as const;
const PRESETS = [
  { value: 'wood', label: '暖木' },
  { value: 'bell', label: '清铃' },
];

const AttentionSettingsPopover: React.FC<AttentionSettingsPopoverProps> = ({
  preferences,
  saving,
  onChange,
}) => {
  const [permission, setPermission] = React.useState(() =>
    getDesktopNotificationPermission(),
  );
  const mutedNow = isTemporarilyMuted(preferences);
  const [dragVolume, setDragVolume] = React.useState<number>();
  const [previewFailed, setPreviewFailed] = React.useState(false);
  const volume =
    dragVolume ?? Math.round((preferences.soundVolume ?? 0.45) * 100);
  const updateSound = (key: SoundScene, patch: Partial<SceneSound>) => {
    void onChange({
      sounds: {
        ...preferences.sounds,
        [key]: { ...preferences.sounds[key], ...patch },
      },
    });
  };
  const preview = async (key: SoundScene) => {
    const played = await previewNotificationSound(
      key,
      preferences.sounds[key].preset,
      volume / 100,
    );
    setPreviewFailed(!played && volume > 0);
  };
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
      style={{
        width: 340,
        maxWidth: '82vw',
        maxHeight: '78vh',
        overflowY: 'auto',
        paddingRight: 4,
      }}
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
        onChange={(e) =>
          void handleLevelChange(e.target.value as AttentionLevel)
        }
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

      <Flex vertical gap={10}>
        <Flex align="center" gap={12}>
          <Text strong>提示音量</Text>
          <Slider
            ariaLabelForHandle="提示音量"
            min={0}
            max={100}
            style={{ flex: 1 }}
            value={volume}
            onChange={setDragVolume}
            onChangeComplete={(value) => {
              setDragVolume(undefined);
              void onChange({ soundVolume: value / 100 });
            }}
          />
          <Text style={{ minWidth: 42, textAlign: 'right' }}>{volume}%</Text>
        </Flex>
        {SCENES.map(({ key, label }) => (
          <Flex key={key} align="center" gap={8} wrap>
            <Switch
              size="small"
              aria-label={`${label}提示音`}
              checked={preferences.sounds[key].enabled}
              onChange={(enabled) => updateSound(key, { enabled })}
            />
            <Text style={{ minWidth: '4em' }}>{label}</Text>
            <Select
              size="small"
              aria-label={`${label}音效`}
              style={{ flex: 1, minWidth: 76 }}
              options={PRESETS}
              value={preferences.sounds[key].preset}
              onChange={(preset) => updateSound(key, { preset })}
            />
            <Button
              size="small"
              aria-label={`试听${label}`}
              icon={<PlayCircleOutlined />}
              onClick={() => void preview(key)}
            >
              试听
            </Button>
          </Flex>
        ))}
        <Text type="secondary" style={{ fontSize: 12 }}>
          切到后台或离开当前窗口后才会播放提示音。回复完成使用「任务完成」的音效，任务受阻使用「需要我」的音效。静音时也可以试听。
        </Text>
        {volume === 0 ? (
          <Text type="secondary">音量为零，调高音量即可试听。</Text>
        ) : previewFailed ? (
          <Text role="status" type="warning">
            未能播放，请允许浏览器播放声音后再次点击试听。
          </Text>
        ) : null}
      </Flex>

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
