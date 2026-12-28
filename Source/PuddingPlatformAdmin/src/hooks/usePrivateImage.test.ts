import { act, renderHook, waitFor } from '@testing-library/react';
import { mockPrivateImages } from '../../tests/mockPrivateImages';
import { useProtectedImage, useVisionImage } from './usePrivateImage';

const path = '/api/workspaces/demo/vision-artifacts/vision-abc';
const fetchImage = mockPrivateImages();

it.each([
  401, 403, 404,
])('reports HTTP %i and downloads again when retryKey changes', async (status) => {
  fetchImage.mockResolvedValueOnce({ ok: false, status });
  const src = '/api/workspaces/team%20a/vision-artifacts/output-1?retry=5';
  const { result, rerender } = renderHook((retryKey?: number) =>
    useProtectedImage(src, retryKey),
  );
  expect(result.current).toMatchObject({ status: 'loading', url: undefined });
  await waitFor(() => expect(result.current.status).toBe('error'));
  expect(result.current.url).toBeUndefined();
  expect(fetchImage).toHaveBeenNthCalledWith(1, src, expect.anything());
  rerender(6);
  expect(result.current.status).toBe('loading');
  await waitFor(() => expect(result.current.status).toBe('loaded'));
  expect(result.current.url).toBe('blob:test-1');
  expect(fetchImage).toHaveBeenNthCalledWith(
    2,
    src.replace('retry=5', 'retry=6'),
    expect.objectContaining({
      headers: { Authorization: 'Bearer test-login' },
    }),
  );
});

it.each([
  'png',
  'jpeg',
  'webp',
  'gif',
  'bmp',
])('accepts image/%s and releases the last reference', async (format) => {
  fetchImage.mockResolvedValueOnce({
    ok: true,
    blob: async () => new Blob(['image'], { type: `image/${format}` }),
  });
  const one = renderHook(() => useProtectedImage(path));
  const two = renderHook(() => useProtectedImage(location.origin + path));
  await waitFor(() => expect(one.result.current.url).toBe('blob:test-1'));
  expect(two.result.current.url).toBe('blob:test-1');
  expect(fetchImage).toHaveBeenCalledTimes(1);
  one.unmount();
  expect(URL.revokeObjectURL).not.toHaveBeenCalled();
  two.unmount();
  expect(URL.revokeObjectURL).toHaveBeenCalledTimes(1);
  expect(URL.revokeObjectURL).toHaveBeenCalledWith('blob:test-1');
});

it('stays idle without a source and never sends credentials outside the allowed routes', () => {
  const { result, rerender } = renderHook((src?: string) =>
    useProtectedImage(src),
  );
  expect(result.current.status).toBe('idle');
  for (const src of [
    '/assets/picture.png',
    `https://example.org${path}`,
    `//example.org${path}`,
    `${path}/nested`,
    `${path}%2Fmore`,
    path.replace('/demo/', '/a%5Cb/'),
  ]) {
    rerender(src);
    expect(result.current.url).toBe(src);
  }
  expect(fetchImage).not.toHaveBeenCalled();
});

it('keeps private images out of the DOM when storage access is denied', () => {
  const storage = jest
    .spyOn(Storage.prototype, 'getItem')
    .mockImplementation(() => {
      throw new DOMException('Unavailable', 'SecurityError');
    });
  try {
    const { result } = renderHook(() => useProtectedImage(path));
    expect(result.current).toMatchObject({ status: 'error', url: undefined });
    expect(fetchImage).not.toHaveBeenCalled();
  } finally {
    storage.mockRestore();
  }
});

it('replaces an existing retry query and shares one retry with all views', async () => {
  fetchImage.mockRejectedValueOnce(new TypeError('offline'));
  const src = `${path}?v=2&retry=1`;
  const first = renderHook(() => useVisionImage(src));
  const second = renderHook(() => useVisionImage(src));
  await waitFor(() => expect(first.result.current.failed).toBe(true));
  act(() => {
    first.result.current.retry();
    second.result.current.retry();
  });
  await waitFor(() => expect(second.result.current.src).toBe('blob:test-1'));
  expect(first.result.current.src).toBe(second.result.current.src);
  expect(fetchImage).toHaveBeenCalledTimes(2);
  expect(fetchImage).toHaveBeenLastCalledWith(
    expect.stringMatching(/vision-abc\?v=2&retry=\d+$/),
    expect.objectContaining({
      headers: { Authorization: 'Bearer test-login' },
      mode: 'same-origin',
      redirect: 'error',
      cache: 'no-store',
    }),
  );
});

it('never falls back to the private URL and picks up a new login on retry', async () => {
  localStorage.removeItem('pudding_token');
  const { result } = renderHook(() => useVisionImage(path));
  expect(result.current.src).toBeUndefined();
  expect(result.current.failed).toBe(true);
  expect(fetchImage).not.toHaveBeenCalled();
  localStorage.setItem('pudding_token', 'second');
  act(() => result.current.retry());
  await waitFor(() => expect(result.current.src).toBe('blob:test-1'));
  expect(fetchImage).toHaveBeenCalledWith(
    path,
    expect.objectContaining({
      headers: { Authorization: 'Bearer second' },
    }),
  );
});

it('drops the previous account’s image before rendering the next one', async () => {
  const { result, rerender } = renderHook(() => useVisionImage(path));
  await waitFor(() => expect(result.current.src).toBe('blob:test-1'));
  localStorage.setItem('pudding_token', 'second');
  rerender();
  expect(result.current.src).toBeUndefined();
  expect(URL.revokeObjectURL).toHaveBeenCalledWith('blob:test-1');
  await waitFor(() => expect(result.current.src).toBe('blob:test-2'));
  expect(fetchImage).toHaveBeenCalledTimes(2);
});

it('aborts a pending download when the last view leaves', () => {
  fetchImage.mockImplementation(() => new Promise(() => {}));
  const first = renderHook(() => useVisionImage(path));
  const second = renderHook(() => useVisionImage(path));
  const { signal } = fetchImage.mock.calls[0][1];
  first.unmount();
  expect(signal.aborted).toBe(false);
  second.unmount();
  expect(signal.aborted).toBe(true);
  expect(fetchImage).toHaveBeenCalledTimes(1);
});

it.each([
  'text/html',
  'image/svg+xml',
])('rejects %s responses without creating a blob URL', async (type) => {
  fetchImage.mockResolvedValueOnce({
    ok: true,
    blob: async () => new Blob(['x'], { type }),
  });
  const { result } = renderHook(() => useVisionImage(path));
  await waitFor(() => expect(result.current.failed).toBe(true));
  expect(result.current.src).toBeUndefined();
  expect(URL.createObjectURL).not.toHaveBeenCalled();
});
