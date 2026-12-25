import { AvatarImage } from '@/components/AvatarImage';
import * as React from 'react';
import type { WorkspaceAgentDto } from '@/services/platform/api';
import { getAgentName } from '../hooks/useChatState';
import {
  agentSource,
  calmIdentityTone,
  isDefaultNeutralAvatar,
} from './agentSource';

export function ProfileAvatar({
  agent,
  size,
}: {
  agent: WorkspaceAgentDto;
  size: number;
}) {
  const name = getAgentName(agent);
  const source = agentSource(agent.cliDriver, agent.cliInstallationId);
  const tone = agent.cliInstallationId
    ? source
    : calmIdentityTone(agent.agentId || name);
  const url = isDefaultNeutralAvatar(agent.avatarId, agent.avatarUrl)
    ? undefined
    : agent.avatarUrl;
  return (
    <AvatarImage
      size={size}
      src={url || undefined}
      style={{
        background: tone.bg,
        color: tone.fg,
        fontSize: size * 0.4,
        fontWeight: 600,
      }}
    >
      {agent.avatarEmoji && agent.avatarEmoji !== '🤖' ? (
        agent.avatarEmoji
      ) : agent.cliInstallationId ? (
        <source.Icon />
      ) : (
        name.charAt(0)
      )}
    </AvatarImage>
  );
}
