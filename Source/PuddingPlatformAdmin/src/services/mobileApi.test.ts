import { request } from '@umijs/max';
import { getAttentionPreferences } from './mobileApi';

jest.mock('@umijs/max', () => ({ request: jest.fn() }));

it('normalizes mobile channel arrays without sending numeric keys back to the server', async () => {
  (request as jest.Mock).mockResolvedValueOnce({ channels: ['mobile_app'] });
  const prefs = await getAttentionPreferences();
  expect(prefs.level).toBe('smart');
  expect(prefs.channels).toEqual({ mobileApp: true, web: true, feishu: false, sms: false });
  (request as jest.Mock).mockResolvedValueOnce({ channels: { web: false } });
  expect((await getAttentionPreferences()).channels?.web).toBe(false);
});

it('keeps the web default for a fresh server profile and honors explicit mutes', async () => {
  const fresh = {
    level: 'muted',
    soundVolume: 0.45,
    lockScreenRedact: true,
    channels: ['mobile_app'],
    quietHours: { enabled: false, start: '22:30', end: '08:00' },
  };
  (request as jest.Mock).mockResolvedValue(fresh);
  expect((await getAttentionPreferences()).level).toBe('smart');
  expect(await getAttentionPreferences({ level: 'muted', soundVolume: 0 })).toMatchObject({
    level: 'muted', soundVolume: 0,
  });
  (request as jest.Mock).mockResolvedValue({ ...fresh, channels: { web: true } });
  expect((await getAttentionPreferences()).level).toBe('muted');
  (request as jest.Mock).mockResolvedValue({ ...fresh, soundVolume: 0 });
  expect((await getAttentionPreferences()).level).toBe('muted');
});
