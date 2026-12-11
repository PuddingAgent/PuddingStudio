import * as React from 'react';
import { fireEvent, render, screen, waitFor } from '@testing-library/react';
import { externalChatContacts, externalChatHistory, sendExternalChatTurn } from '@/services/platform/agentAdapters';
import ExternalAgentChatDrawer from './ExternalAgentChatDrawer';

jest.mock('@/services/platform/agentAdapters', () => ({
  externalChatContacts: jest.fn(), externalChatHistory: jest.fn(), sendExternalChatTurn: jest.fn(),
}));

beforeEach(() => {
  jest.clearAllMocks();
  (externalChatContacts as jest.Mock).mockResolvedValue([{agentId:'a', name:'外部助手', online:false}]);
  (externalChatHistory as jest.Mock).mockResolvedValue({items:[], before:null});
});

test('离线发送失败可重试同一操作，随后读取对应回复', async () => {
  (sendExternalChatTurn as jest.Mock).mockRejectedValueOnce(new Error('network')).mockResolvedValueOnce({messageId:'m'});
  render(<ExternalAgentChatDrawer workspace="w" initialAgent="a" onSelect={jest.fn()} onClose={jest.fn()} />);
  const input = await screen.findByLabelText('消息');
  fireEvent.change(input,{target:{value:'hello'}});
  const button = screen.getByRole('button',{name:'加入离线队列'});
  fireEvent.click(button);
  await screen.findByText('发送未确认，可重试这条消息');
  const first = (sendExternalChatTurn as jest.Mock).mock.calls[0];
  expect(first).toEqual(['w','a',expect.stringMatching(/^[0-9a-f-]{36}$/i),'hello']);
  (externalChatHistory as jest.Mock).mockResolvedValue({items:[{sequence:1,messageId:'m',text:'hello',state:'completed',reply:'world'}]});
  fireEvent.click(button);
  await screen.findByText('world');
  expect((sendExternalChatTurn as jest.Mock).mock.calls[1]).toEqual(first);
});

test('只展示当前工作区注册的联系人，旧选中项不能发送', async () => {
  render(<ExternalAgentChatDrawer workspace="other" initialAgent="unknown" onSelect={jest.fn()} onClose={jest.fn()} />);
  await waitFor(() => expect(externalChatContacts).toHaveBeenCalledWith('other'));
  await screen.findByRole('combobox',{name:'选择外部智能体'});
  expect(screen.queryByLabelText('消息')).toBeNull();
  expect(externalChatHistory).not.toHaveBeenCalled();
});
