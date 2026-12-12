import { ApiOutlined, CodeOutlined, CompassOutlined, ThunderboltOutlined, RobotOutlined } from '@ant-design/icons';

export interface AgentSourceMeta {
  label: string;
  Icon: typeof ApiOutlined;
  /** Calm Studio 柔和浅色底 + 深色前景色 */
  bg: string;
  fg: string;
}

export const agentSources: Record<string, AgentSourceMeta> = {
  api: { label: 'API', Icon: ApiOutlined, bg: '#eef2ff', fg: '#3b5bdb' },
  dsh: { label: 'DSH', Icon: ThunderboltOutlined, bg: '#fff0f6', fg: '#c2255c' },
  codex: { label: 'Codex', Icon: CodeOutlined, bg: '#edf2ff', fg: '#364fc7' },
  antigravity: { label: '反重力', Icon: CompassOutlined, bg: '#e6fcf5', fg: '#099268' },
  claude: { label: 'Claude', Icon: RobotOutlined, bg: '#fff4e6', fg: '#d9480f' },
};

const calmPalettes = [
  { bg: '#eef2ff', fg: '#3b5bdb' },
  { bg: '#e6fcf5', fg: '#099268' },
  { bg: '#fff4e6', fg: '#d9480f' },
  { bg: '#f3f0ff', fg: '#6741d9' },
  { bg: '#e7f5ff', fg: '#1971c2' },
  { bg: '#fff0f6', fg: '#c2255c' },
];

export function calmIdentityTone(seed: string): { bg: string; fg: string } {
  let hash = 0;
  for (let i = 0; i < seed.length; i += 1) {
    hash = ((hash << 5) - hash + seed.charCodeAt(i)) | 0;
  }
  return calmPalettes[Math.abs(hash) % calmPalettes.length];
}

export function isDefaultNeutralAvatar(avatarId?: string | null, avatarUrl?: string | null): boolean {
  return avatarId === 'neutral' || Boolean(avatarUrl?.endsWith('/agent-avatar-neutral.png'));
}

export function agentSource(driver?: string, installation?: string): AgentSourceMeta {
  return agentSources[driver as keyof typeof agentSources] ??
    (installation || driver
      ? { label: 'CLI', Icon: CodeOutlined, bg: '#f1f3f5', fg: '#495057' }
      : agentSources.api);
}
