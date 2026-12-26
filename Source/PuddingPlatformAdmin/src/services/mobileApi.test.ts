import { request } from '@umijs/max';
import { getAttentionPreferences } from './mobileApi';

jest.mock('@umijs/max', () => ({ request: jest.fn() }));

it('normalizes mobile channel arrays without sending numeric keys back to the server', async () => {
  (request as jest.Mock).mockResolvedValueOnce({ channels: ['mobile_app'] });
  const prefs = await getAttentionPreferences();
  expect(prefs.level).toBe('muted');
  expect(prefs.channels).toEqual({ mobileApp: true, web: true, feishu: false, sms: false });
  (request as jest.Mock).mockResolvedValueOnce({ channels: { web: false } });
  expect((await getAttentionPreferences()).channels?.web).toBe(false);
});
