import { ApiOutlined, CodeOutlined, CompassOutlined, ThunderboltOutlined, RobotOutlined } from '@ant-design/icons';

export const agentSources = {
  api: { label: 'API', Icon: ApiOutlined },
  dsh: { label: 'DSH', Icon: ThunderboltOutlined },
  codex: { label: 'Codex', Icon: CodeOutlined },
  antigravity: { label: '反重力', Icon: CompassOutlined },
  claude: { label: 'Claude', Icon: RobotOutlined },
};

export function agentSource(driver?: string, installation?: string) {
  return agentSources[driver as keyof typeof agentSources] ??
    (installation || driver ? { label: 'CLI', Icon: CodeOutlined } : agentSources.api);
}
