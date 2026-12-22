import { fireEvent, render, screen, waitFor } from '@testing-library/react';
import * as React from 'react';
import { getAgentMessageQueue } from '@/services/platform/api';
import { DeliveryCheck } from './DeliveryCheck';

jest.mock('@/services/platform/api', () => ({ getAgentMessageQueue: jest.fn() }));
const query = getAgentMessageQueue as jest.Mock;
const props = { workspaceId: 'ws', agentId: 'agent', roomId: 'room', close: jest.fn() };

it('checks only the current conversation and copies the original without replaying it', async () => {
  const item = { workspaceId: 'ws', deliveryId: 'd', roomId: 'room', status: 'dead_letter', content: '请核对文档' };
  query.mockResolvedValueOnce({ items: [
    item,
    { ...item, roomId: 'other', content: '其他会话' },
    { ...item, workspaceId: 'other', content: '其他工作区' },
    { ...item, status: 'delivered', content: '已送达' },
  ] });
  const original = Object.getOwnPropertyDescriptor(navigator, 'clipboard');
  const writeText = jest.fn().mockResolvedValue(undefined);
  Object.defineProperty(navigator, 'clipboard', { configurable: true, value: { writeText } });
  try {
    render(<DeliveryCheck {...props} />);
    expect(await screen.findByText('请核对文档')).toBeTruthy();
    expect(query).toHaveBeenCalledWith('ws', 'agent', { roomId: 'room', includeTerminal: true, limit: 200 });
    expect(screen.queryByText(/其他会话|其他工作区|已送达/)).toBeNull();
    expect(screen.getByText('dead_letter').closest('details')!.open).toBe(false);
    expect(writeText).not.toHaveBeenCalled();
    fireEvent.click(screen.getByText('复制消息原文'));
    await waitFor(() => expect(writeText).toHaveBeenCalledWith(item.content));
    expect(await screen.findByText(/已复制/)).toBeTruthy();
  } finally {
    if (original) Object.defineProperty(navigator, 'clipboard', original);
    else Reflect.deleteProperty(navigator, 'clipboard');
  }
});

it('shows a real retry on a failed read', async () => {
  query.mockRejectedValueOnce(new Error('new_queue_fault')).mockResolvedValueOnce({ items: [] });
  render(<DeliveryCheck {...props} />);
  expect((await screen.findByText('new_queue_fault')).closest('details')!.open).toBe(false);
  fireEvent.click(screen.getByText('重新检查'));
  expect(await screen.findByText(/未发现停止重试/)).toBeTruthy();
});
