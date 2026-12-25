// ── AgentAvatar：Agent 头像组件 ─────────────────────────────
import { useAvatarImage } from '@/components/AvatarImage';
import React, { useState } from 'react';
import { useChatMessageStyles } from '../styles/messageStyleContext';
import { agentSource, calmIdentityTone, isDefaultNeutralAvatar } from './agentSource';

interface AgentAvatarProps {
  agentId?: string;
  name?: string;
  emoji?: string;
  color?: string;
  imageUrl?: string;
  cliDriver?: string;
  cliInstallationId?: string;
  onClick?: (e: React.MouseEvent) => void;
}

const AgentAvatar: React.FC<AgentAvatarProps> = ({
  agentId,
  name,
  emoji,
  color,
  imageUrl,
  cliDriver,
  cliInstallationId,
  onClick,
}) => {
  const { styles } = useChatMessageStyles();
  const [failedUrl, setFailedUrl] = useState<string>();
  const validImageUrl = useAvatarImage(isDefaultNeutralAvatar(undefined, imageUrl) ? undefined : imageUrl);

  // 图片加载失败时回退到自定义 emoji / 柔和身份色块，与左栏视觉统一
  if (validImageUrl && validImageUrl !== failedUrl) {
    return (
      <div
        className={styles.agentAvatarWrapper}
        onClick={onClick}
        style={onClick ? { cursor: 'pointer' } : undefined}
      >
        <img
          src={validImageUrl}
          alt=""
          className={styles.agentAvatarImg}
          onError={() => setFailedUrl(validImageUrl)}
        />
      </div>
    );
  }

  const source = agentSource(cliDriver, cliInstallationId);
  const tone = cliInstallationId || cliDriver
    ? source
    : calmIdentityTone(agentId || name || color || 'agent');
  // 忽略历史默认的通用 🤖，保持与左栏柔和首字/引擎图标一致
  const customEmoji = emoji && emoji.trim() !== '🤖' ? emoji.trim() : undefined;
  return (
    <div
      className={styles.agentAvatarWrapper}
      onClick={onClick}
      style={{
        background: tone.bg,
        color: tone.fg,
        border: '1px solid color-mix(in srgb, currentColor 14%, transparent)',
        fontWeight: 600,
        cursor: onClick ? 'pointer' : undefined,
      }}
    >
      {customEmoji || (cliInstallationId || cliDriver ? <source.Icon /> : (name ? name.trim().charAt(0).toUpperCase() : 'A'))}
    </div>
  );
};

export default React.memo(AgentAvatar);
