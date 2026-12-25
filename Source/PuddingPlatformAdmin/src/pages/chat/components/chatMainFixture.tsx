import { render } from '@testing-library/react';
import * as React from 'react';
import ChatMain from './ChatMain';

const workspace = {
  workspaceId: 'default',
  name: '默认工作区',
  isEnabled: true,
  isFrozen: false,
} as any;

const agents = [
  {
    agentId: 'agent-1',
    name: '默认助手',
    avatarId: 'thinking',
    isEnabled: true,
    isFrozen: false,
  },
  {
    agentId: 'agent-2',
    name: '分析助手',
    isEnabled: true,
    isFrozen: false,
  },
] as any[];

export const createChatMainElement = ({
  onAgentChange = jest.fn(),
  selectedSessionId = null,
  turns = [],
  loading = false,
  chatInteractionRuntimeEvents = [],
  subAgentCards = {},
  onInputChange = jest.fn(),
  onSendWithMetadata,
  conversationView,
  channelConversationTitle,
  selectedAgent,
}: {
  onAgentChange?: jest.Mock;
  selectedSessionId?: string | null;
  turns?: any[];
  loading?: boolean;
  chatInteractionRuntimeEvents?: any[];
  subAgentCards?: any;
  onInputChange?: jest.Mock;
  onSendWithMetadata?: jest.Mock;
  conversationView?: any;
  channelConversationTitle?: string;
  selectedAgent?: any;
} = {}) => (
  <ChatMain
    sidebarOpen
    onToggleSidebar={jest.fn()}
    workspaces={[workspace]}
    workspaceId="default"
    workspaceLoading={false}
    wsOpts={[{ value: 'default', label: '默认工作区', disabled: false }]}
    onWorkspaceChange={jest.fn()}
    agents={agents}
    agentId="agent-1"
    agentLoading={false}
    agOpts={agents.map((agent) => ({
      value: agent.agentId,
      label: agent.name,
      disabled: false,
    }))}
    selectedAgent={selectedAgent ?? agents[0]}
    onAgentChange={onAgentChange}
    onCreateWorkspace={jest.fn()}
    selectedSessionId={selectedSessionId}
    turns={turns}
    conversationView={conversationView}
    channelConversationTitle={channelConversationTitle}
    chatInteractionRuntimeEvents={chatInteractionRuntimeEvents}
    subAgentCards={subAgentCards}
    historyLoading={false}
    loadingMore={false}
    hasMoreMessages={false}
    error={null}
    onClearError={jest.fn()}
    onLoadMore={jest.fn()}
    inputValue=""
    onInputChange={onInputChange}
    onKeyDown={jest.fn()}
    loading={loading}
    onSend={jest.fn()}
    onSendWithMetadata={onSendWithMetadata}
    onStop={jest.fn()}
    onExport={jest.fn()}
    disabled={false}
    tLimit={0}
    tUsed={0}
    tPct={0}
    formatTime={(ts) => String(ts)}
    onDeleteTurn={jest.fn()}
    onContextMenu={jest.fn()}
    onRerunTurn={jest.fn()}
    onPinTurn={jest.fn()}
    messageListRef={React.createRef()}
    listEndRef={React.createRef()}
  />
);

export const renderChatMain = (
  options: Parameters<typeof createChatMainElement>[0] = {},
) => render(createChatMainElement(options));
