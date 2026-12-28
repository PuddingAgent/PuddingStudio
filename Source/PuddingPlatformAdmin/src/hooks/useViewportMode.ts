import { useSyncExternalStore } from 'react';
import { viewportMode } from '@/utils/viewport';

function subscribe(update: () => void) {
  window.addEventListener('resize', update);
  return () => window.removeEventListener('resize', update);
}

export function useViewportMode() {
  return useSyncExternalStore(
    subscribe,
    () => viewportMode(window.innerWidth),
    () => 'desktop' as const,
  );
}
