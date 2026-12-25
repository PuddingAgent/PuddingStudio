import { renderHook, waitFor } from '@testing-library/react';
import { useAvatarImage } from './AvatarImage';

it('only downloads private local images with the login token and releases the shared image on unmount', async () => {
  const fetchBefore = global.fetch;
  const create = URL.createObjectURL;
  const revoke = URL.revokeObjectURL;
  const url = '/api/workspaces/team/agents/a/avatar?v=2';
  global.fetch = jest.fn().mockResolvedValue({ ok: true, blob: async () => new Blob(['x'], { type: 'image/png' }) });
  URL.createObjectURL = jest.fn().mockReturnValue('blob:avatar');
  URL.revokeObjectURL = jest.fn();
  localStorage.setItem('pudding_token', 'unit-test');
  try {
    const one = renderHook((src) => useAvatarImage(src), { initialProps: url });
    const two = renderHook(() => useAvatarImage(url));
    await waitFor(() => expect(one.result.current).toBe('blob:avatar'));
    expect(two.result.current).toBe('blob:avatar');
    expect(fetch).toHaveBeenCalledTimes(1);
    expect(fetch).toHaveBeenCalledWith(url, expect.objectContaining({
      headers: { Authorization: 'Bearer unit-test' }, mode: 'same-origin', redirect: 'error',
    }));
    one.rerender('https://example.test' + url);
    expect(one.result.current).toBe('https://example.test' + url);
    one.rerender('/assets/agent-avatars/preset.png');
    expect(fetch).toHaveBeenCalledTimes(1);
    expect(URL.revokeObjectURL).not.toHaveBeenCalled();
    two.unmount();
    await waitFor(() => expect(URL.revokeObjectURL).toHaveBeenCalledWith('blob:avatar'));
    one.unmount();
  } finally {
    localStorage.removeItem('pudding_token');
    global.fetch = fetchBefore;
    URL.createObjectURL = create;
    URL.revokeObjectURL = revoke;
  }
});
