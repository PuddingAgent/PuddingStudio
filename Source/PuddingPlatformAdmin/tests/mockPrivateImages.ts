import { cleanup } from '@testing-library/react';

/** Exercise the real fetch / Blob lifecycle without loading images from the network. */
export function mockPrivateImages() {
  const originalFetch = global.fetch;
  const create = URL.createObjectURL;
  const revoke = URL.revokeObjectURL;
  const fetchImage = jest.fn();
  beforeEach(() => {
    localStorage.setItem('pudding_token', 'test-login');
    global.fetch = fetchImage.mockReset().mockResolvedValue({
      ok: true,
      blob: async () => new Blob(['image'], { type: 'image/png' }),
    });
    let count = 0;
    URL.createObjectURL = jest.fn(() => `blob:test-${++count}`);
    URL.revokeObjectURL = jest.fn();
  });
  afterEach(() => {
    cleanup();
    localStorage.removeItem('pudding_token');
    global.fetch = originalFetch;
    URL.createObjectURL = create;
    URL.revokeObjectURL = revoke;
  });
  return fetchImage;
}
