import type { SessionFailure } from '../types';

interface Handlers<T> {
  event(frame: T): void;
  disconnected(error: SessionFailure): void;
}

type Subscribe<T> = (
  id: string,
  cursor: number,
  handlers: Handlers<T>,
) => () => void;

/** Physical stream lifetime shared by controlled and independently bound surfaces.
 * Projection, snapshot recovery and the cursor belong to the caller. */
export function createSessionStream<T>() {
  let generation = 0;
  let release: (() => void) | undefined;
  let timer: number | undefined;

  function stop() {
    ++generation;
    clearTimeout(timer);
    timer = undefined;
    const dispose = release;
    release = undefined;
    dispose?.();
  }

  function open(
    id: string,
    cursor: number,
    subscribe: Subscribe<T>,
    handlers: Handlers<T>,
  ) {
    stop();
    const expected = generation;
    const disconnected = (error: SessionFailure) => {
      if (expected !== generation) return;
      stop();
      handlers.disconnected(error);
    };
    try {
      const dispose = subscribe(id, cursor, {
        event(frame) {
          if (expected !== generation) return;
          try {
            handlers.event(frame);
          } catch {
            // A failed projection has not committed its cursor yet.
            disconnected({});
          }
        },
        disconnected,
      });
      // Even synchronous transport failures must release the returned handle.
      if (expected !== generation) {
        dispose();
        return false;
      }
      release = dispose;
      return true;
    } catch (error) {
      disconnected(error as SessionFailure);
      return false;
    }
  }

  function retry(delay: number, next: () => void) {
    if (timer !== undefined) return timer;
    stop();
    const expected = generation;
    timer = window.setTimeout(
      () => {
        if (expected !== generation) return;
        timer = undefined;
        next();
      },
      Math.min(30000, delay),
    );
    return timer;
  }

  return { open, retry, stop };
}
