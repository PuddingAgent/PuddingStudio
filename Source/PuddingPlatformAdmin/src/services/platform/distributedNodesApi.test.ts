import {
  extractNodeCapabilityTags,
  formatCountdownSeconds,
  formatNodeOsArch,
  getNodeDisabledReason,
  getNodeStateMeta,
  isRemoteNodeSelectable,
  LOCAL_NODE_VALUE,
  pickRecommendedNode,
  type DistributedNodeDto,
} from './distributedNodesApi';

const baseNode: DistributedNodeDto = {
  nodeId: '11111111-1111-1111-1111-111111111111',
  name: 'Ubuntu-Build',
  os: 'linux',
  capabilities: { os: 'linux', arch: 'x64', shell: 'bash', git: 'true' },
  state: 'Online',
  lastHeartbeat: '2026-12-30T00:00:00Z',
  generation: 1,
  rttMs: 25,
  agentId: null,
  selectable: true,
  draining: false,
};

describe('distributedNodesApi helpers', () => {
  it('picks lowest-RTT selectable remote node for admin when enabled, otherwise local', () => {
    const slow: DistributedNodeDto = { ...baseNode, nodeId: 'n-slow', rttMs: 90 };
    const fast: DistributedNodeDto = { ...baseNode, nodeId: 'n-fast', rttMs: 12 };
    const busy: DistributedNodeDto = {
      ...baseNode,
      nodeId: 'n-busy',
      rttMs: 3,
      agentId: 'agent-1',
      selectable: false,
    };

    expect(
      pickRecommendedNode(
        { enabled: true, local: LOCAL_NODE_VALUE, nodes: [busy, slow, fast] },
        true,
      ),
    ).toBe('n-fast');

    expect(
      pickRecommendedNode(
        { enabled: true, local: LOCAL_NODE_VALUE, nodes: [busy, slow, fast] },
        false,
      ),
    ).toBe(LOCAL_NODE_VALUE);

    expect(
      pickRecommendedNode(
        { enabled: false, local: LOCAL_NODE_VALUE, nodes: [fast] },
        true,
      ),
    ).toBe(LOCAL_NODE_VALUE);
  });

  it('disables offline, draining, revoked, occupied, and non-admin remote nodes', () => {
    expect(isRemoteNodeSelectable(baseNode, { canAdmin: true })).toBe(true);
    expect(getNodeDisabledReason(baseNode, { canAdmin: false })).toBe('仅管理员可选');
    expect(
      getNodeDisabledReason({ ...baseNode, state: 'Offline', selectable: false }, { canAdmin: true }),
    ).toBe('离线');
    expect(
      getNodeDisabledReason({ ...baseNode, draining: true, state: 'Draining', selectable: false }, { canAdmin: true }),
    ).toBe('暂停派单');
    expect(
      getNodeDisabledReason({ ...baseNode, state: 'Revoked', selectable: false }, { canAdmin: true }),
    ).toBe('已吊销');
    expect(
      getNodeDisabledReason({ ...baseNode, agentId: 'agent-other', selectable: false }, { canAdmin: true }),
    ).toBe('已占用');
    expect(
      isRemoteNodeSelectable(
        { ...baseNode, agentId: 'agent-self', selectable: false },
        { canAdmin: true, currentAgentId: 'agent-self' },
      ),
    ).toBe(true);
  });

  it('formats OS/arch, capability tags, states, and countdowns cleanly', () => {
    expect(formatNodeOsArch(baseNode)).toBe('Linux / x64');
    expect(formatNodeOsArch({ os: null, capabilities: {} })).toBe('未上报');
    expect(extractNodeCapabilityTags(baseNode.capabilities)).toEqual(['终端: bash', 'Git']);
    expect(getNodeStateMeta('Online').label).toBe('在线');
    expect(getNodeStateMeta('Suspect').label).toBe('疑似失联');
    expect(getNodeStateMeta('Online', true).label).toBe('暂停派单');
    expect(getNodeStateMeta('Revoked').label).toBe('已吊销');
    expect(formatCountdownSeconds(125)).toBe('2 分 05 秒');
    expect(formatCountdownSeconds(9)).toBe('9 秒');
    expect(formatCountdownSeconds(0)).toBe('已过期');
  });
});
