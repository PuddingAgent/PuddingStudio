import { fireEvent, render, screen, waitFor } from '@testing-library/react';
import * as React from 'react';
import { updateAttentionPreferences } from '@/services/mobileApi';
import { attentionCenter } from '@/utils/attentionCenter';
import { previewNotificationSound } from '@/utils/notificationSound';
import { useAttentionPreferences } from '../hooks/useAttentionPreferences';
import AttentionSettingsPopover from './AttentionSettingsPopover';

jest.mock('@/utils/notificationSound', () => ({
  ...jest.requireActual('@/utils/notificationSound'),
  previewNotificationSound: jest.fn(async () => true),
}));
jest.mock('@/services/mobileApi', () => ({
  ...jest.requireActual('@/services/mobileApi'),
  updateAttentionPreferences: jest.fn(async (preferences) => preferences),
}));

function Settings() {
  const { preferences, updatePreferences } = useAttentionPreferences();
  return (
    <AttentionSettingsPopover
      preferences={preferences}
      onChange={updatePreferences}
    />
  );
}

beforeEach(() => {
  jest.clearAllMocks();
  attentionCenter.resetForTests();
});

it('静音时可独立切换场景、选音和试听，音色不发给旧接口', async () => {
  attentionCenter.setPreferences({ level: 'muted', soundVolume: 0.62 }, false);
  render(<Settings />);
  fireEvent.click(screen.getByRole('switch', { name: '任务完成提示音' }));
  expect(
    screen
      .getByRole('switch', { name: '任务完成提示音' })
      .getAttribute('aria-checked'),
  ).toBe('false');
  expect(
    screen
      .getByRole('switch', { name: '需要我提示音' })
      .getAttribute('aria-checked'),
  ).toBe('true');
  const select = screen.getByRole('combobox', { name: '任务完成音效' });
  fireEvent.keyDown(select, { key: 'ArrowDown', which: 40, keyCode: 40 });
  fireEvent.keyDown(select, { key: 'ArrowDown', which: 40, keyCode: 40 });
  fireEvent.keyDown(select, { key: 'Enter', which: 13, keyCode: 13 });
  await waitFor(() =>
    expect(attentionCenter.getPreferences().sounds.completion.preset).toBe(
      'bell',
    ),
  );
  fireEvent.click(screen.getByRole('button', { name: '试听任务完成' }));
  fireEvent.click(screen.getByRole('button', { name: '试听需要我' }));
  expect(previewNotificationSound).toHaveBeenCalledWith(
    'completion',
    'bell',
    0.62,
  );
  expect(previewNotificationSound).toHaveBeenCalledWith(
    'attention',
    'bell',
    0.62,
  );
  expect(updateAttentionPreferences).not.toHaveBeenCalled();
});

it('音量滑杆从 45% 开始，键盘调整后按小数同步', async () => {
  render(<Settings />);
  const slider = screen.getByRole('slider', { name: '提示音量' });
  expect(slider.getAttribute('aria-valuenow')).toBe('45');
  fireEvent.keyDown(slider, { key: 'ArrowRight', keyCode: 39, which: 39 });
  fireEvent.keyUp(slider, { key: 'ArrowRight', keyCode: 39, which: 39 });
  await waitFor(() =>
    expect(updateAttentionPreferences).toHaveBeenCalledWith(
      expect.objectContaining({ soundVolume: 0.46 }),
    ),
  );
  expect(
    jest.mocked(updateAttentionPreferences).mock.calls[0][0],
  ).not.toHaveProperty('sounds');
});
