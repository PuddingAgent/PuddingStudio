import {
  DEFAULT_MCP_PERMISSION_GROUPS,
  MCP_PERMISSION_GROUPS,
} from '@/services/platform/mcpBindingsApi';
import type {
  ExternalAgentBindingDto,
  McpBindingConnectionDto,
} from '@/services/platform/mcpBindingsApi';
import {
  buildMcpOnboardingPrompt,
  buildMcpServersJson,
  extractLoopbackEndpointLabel,
  formatMcpApiError,
  isMcpPortFallback,
  normalizeMcpPermissions,
  validateMcpPortDraft,
} from './mcpPayload';

const sampleBinding: ExternalAgentBindingDto = {
  agentId: 'mcp.abc123',
  workspaceId: 'default',
  actorId: 'admin',
  displayName: 'WorkBuddy 助手',
  enabled: true,
  allowedHubPermissions: [...DEFAULT_MCP_PERMISSION_GROUPS],
  allowedToolPacks: [],
  budgetPolicy: { messageBudget: 16, hopBudget: 2 },
  tokenActive: true,
  createdAt: '2026-12-24T00:00:00Z',
  tokenIssuedAt: '2026-12-24T00:00:00Z',
  tokenRevokedAt: null,
};

const sampleConnection: McpBindingConnectionDto = {
  agentId: 'mcp.abc123',
  workspaceId: 'default',
  displayName: 'WorkBuddy 助手',
  allowedHubPermissions: [...DEFAULT_MCP_PERMISSION_GROUPS],
  enabled: true,
  tokenActive: true,
  listening: true,
  url: 'http://127.0.0.1:43123/mcp',
  httpToolsUrl: 'http://127.0.0.1:43123/api/local-hub/v1/tools/',
  mcpServers: {
    pudding: {
      type: 'http',
      url: 'http://127.0.0.1:43123/mcp',
      headers: {
        authorization: 'Bearer {tokenOnce}',
      },
    },
  },
  instructions: '先调用 hub_whoami 核对身份',
};

describe('mcpPayload helpers', () => {
  it('always locks hub.identity and falls back to defaults', () => {
    expect(normalizeMcpPermissions()).toEqual([...DEFAULT_MCP_PERMISSION_GROUPS]);
    expect(
      normalizeMcpPermissions([MCP_PERMISSION_GROUPS.TASK_MANAGE]),
    ).toEqual([
      MCP_PERMISSION_GROUPS.IDENTITY,
      MCP_PERMISSION_GROUPS.TASK_MANAGE,
    ]);
  });

  it('builds wrapped mcpServers JSON with normalized Authorization header and token substitution', () => {
    const withToken = JSON.parse(
      buildMcpServersJson(sampleConnection, 'pdm_secret_token'),
    );
    expect(withToken).toEqual({
      mcpServers: {
        pudding: {
          type: 'http',
          url: 'http://127.0.0.1:43123/mcp',
          headers: {
            Authorization: 'Bearer pdm_secret_token',
          },
        },
      },
    });

    const literal = JSON.parse(buildMcpServersJson(sampleConnection, 'test$&$$'));
    expect(literal.mcpServers.pudding.headers.Authorization).toBe('Bearer test$&$$');

    const templateOnly = JSON.parse(buildMcpServersJson(sampleConnection, null));
    expect(templateOnly.mcpServers.pudding.headers.Authorization).toBe(
      'Bearer {tokenOnce}',
    );
  });

  it('builds onboarding prompt reflecting exact granted permissions and token', () => {
    const basePrompt = buildMcpOnboardingPrompt({
      binding: sampleBinding,
      connection: sampleConnection,
      tokenOnce: 'pdm_once_123',
      workspaceName: '默认工作区',
    });

    expect(basePrompt).toContain('http://127.0.0.1:43123/mcp');
    expect(basePrompt).toContain('Bearer pdm_once_123');
    expect(basePrompt).toContain('hub_whoami');
    expect(basePrompt).toContain('hub_send_and_wait');
    expect(basePrompt).not.toContain('hub_task_create');
    expect(basePrompt).not.toContain('hub_agent_');
    expect(basePrompt).not.toContain('hub_memory_search');

    const expandedPrompt = buildMcpOnboardingPrompt({
      binding: {
        ...sampleBinding,
        allowedHubPermissions: [
          ...DEFAULT_MCP_PERMISSION_GROUPS,
          MCP_PERMISSION_GROUPS.TASK_MANAGE,
          MCP_PERMISSION_GROUPS.AGENT_MANAGE,
          MCP_PERMISSION_GROUPS.MEMORY_SEARCH,
        ],
      },
      connection: sampleConnection,
      tokenOnce: 'pdm_once_123',
    });

    expect(expandedPrompt).toContain('hub_task_create');
    for (const action of ['list', 'create', 'update', 'set_state', 'reclaim']) {
      expect(expandedPrompt).toContain(`hub_agent_${action}`);
    }
    expect(expandedPrompt).toContain('targetAgentId');
    expect(expandedPrompt).toContain('operationId');
    expect(expandedPrompt).toContain('hub_memory_search');
  });

  it('extracts loopback host:port and maps API errors to friendly copy', () => {
    expect(extractLoopbackEndpointLabel('http://127.0.0.1:43123/mcp')).toBe(
      '127.0.0.1:43123',
    );
    expect(extractLoopbackEndpointLabel(null)).toBeNull();
    expect(formatMcpApiError({ response: { status: 403 } }, 'fallback')).toContain(
      '仅支持本机访问',
    );
    const title = '只有系统管理员可以修改本机 MCP 端口';
    expect(
      formatMcpApiError(
        { response: { status: 403, data: { title } } },
        'fallback',
      ),
    ).toBe(title);
    expect(
      formatMcpApiError(
        { response: { status: 403, data: { title: 'Forbidden' } } },
        'fallback',
      ),
    ).toContain('仅支持本机访问');
    expect(formatMcpApiError({ response: { status: 404 } }, 'fallback')).toContain(
      '未找到',
    );
    expect(
      formatMcpApiError(
        { response: { status: 400, data: '名称不能为空' } },
        'fallback',
      ),
    ).toBe('名称不能为空');
    expect(
      formatMcpApiError(
        {
          response: {
            status: 409,
            data: {
              title: '端口无法监听',
              detail: '端口 10596 无法监听（可能已被其他程序占用），已恢复到原端口。',
            },
          },
        },
        'fallback',
        { conflictFallback: '自定义冲突提示' },
      ),
    ).toContain('端口 10596 无法监听');
    expect(
      formatMcpApiError(
        { response: { status: 409, data: { detail: 'PORT_IN_USE' } } },
        'fallback',
        { conflictFallback: '端口 10596 已被其他程序占用，请换一个端口重试。' },
      ),
    ).toBe('端口 10596 已被其他程序占用，请换一个端口重试。');
  });

  it('validates port drafts and detects fallback port mismatch', () => {
    expect(validateMcpPortDraft(10596)).toBeNull();
    expect(validateMcpPortDraft(1)).toBeNull();
    expect(validateMcpPortDraft(65535)).toBeNull();
    expect(validateMcpPortDraft(null)).toContain('1–65535');
    expect(validateMcpPortDraft(0)).toContain('1–65535');
    expect(validateMcpPortDraft(70000)).toContain('1–65535');
    expect(validateMcpPortDraft(105.5)).toContain('整数');

    expect(
      isMcpPortFallback({ listening: true, port: 10596, activePort: 51234 }),
    ).toBe(true);
    expect(
      isMcpPortFallback({ listening: true, port: 10596, activePort: 10596 }),
    ).toBe(false);
    expect(
      isMcpPortFallback({ listening: false, port: 10596, activePort: null }),
    ).toBe(false);
    expect(
      isMcpPortFallback({ listening: true, port: 0, activePort: 51234 }),
    ).toBe(false);
  });
});
