import { useAvatarImage } from '../../../hooks/usePrivateImage';
import React, { useState, type ReactNode } from 'react';
import styles from './AgentAvatarBadge.less';

const labels = {
  idle: '空闲',
  running: '运行中',
  waiting: '等待中',
  error: '出错',
  reclaimed: '已回收，只读',
};

export interface AgentAvatarBadgeProps {
  name: string;
  lifecycle: 'Resident' | 'TaskBound';
  runtimeStatus: keyof typeof labels;
  avatarUrl?: string;
  roleIllustration?: string;
  roleIcon?: ReactNode;
  reducedMotion?: boolean;
}

export function AgentAvatarBadge({
  name,
  lifecycle,
  runtimeStatus,
  avatarUrl,
  roleIllustration,
  roleIcon,
  reducedMotion,
}: AgentAvatarBadgeProps) {
  const [failed, setFailed] = useState<string[]>([]);
  const image = useAvatarImage(avatarUrl);
  const src = [image, roleIllustration].find(
    (url) => url && !failed.includes(url),
  );
  const label = [
    name,
    lifecycle === 'Resident' ? '常驻' : '任务临时',
    labels[runtimeStatus],
  ].join('，');
  return (
    <span
      className={styles.badge}
      role="img"
      aria-label={label}
      title={label}
      data-status={runtimeStatus}
      data-motion={reducedMotion ? 'off' : 'auto'}
    >
      <span className={styles.face}>
        {src ? (
          <img
            key={src}
            alt=""
            src={src}
            onError={() => setFailed((previous) => [...previous, src])}
          />
        ) : (
          (roleIcon ?? Array.from(name.trim())[0] ?? '助')
        )}
      </span>
      <span className={styles.dot} aria-hidden />
      {runtimeStatus === 'reclaimed' && (
        <span className={styles.lock}>只读</span>
      )}
    </span>
  );
}

export default AgentAvatarBadge;
