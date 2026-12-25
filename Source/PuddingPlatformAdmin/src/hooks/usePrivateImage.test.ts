import { act, renderHook, waitFor } from '@testing-library/react';
import { mockPrivateImages } from '../../tests/mockPrivateImages';
import { useVisionImage } from './usePrivateImage';

const path = '/api/workspaces/demo/vision-artifacts/vision-abc';
const fetchImage = mockPrivateImages();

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
