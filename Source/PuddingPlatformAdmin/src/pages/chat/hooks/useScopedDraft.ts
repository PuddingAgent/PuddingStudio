import { useCallback, useRef, useState, type SetStateAction } from 'react';

// Capture the destination in the setter as well. A late send failure must restore
// the original draft even if the operator is now typing in another conversation.
export function useScopedDraft<T>(key: string, initial: T) {
  const empty = useRef(initial);
  const [drafts, setDrafts] = useState<Record<string, T>>({});
  const update = useCallback(
    (next: SetStateAction<T>) => {
      setDrafts((old) => {
        const current = old[key] ?? empty.current;
        const value =
          typeof next === 'function' ? (next as (prev: T) => T)(current) : next;
        if (value === current) return old;
        const copy = { ...old };
        if (value === empty.current || (Array.isArray(value) && !value.length))
          delete copy[key];
        else copy[key] = value;
        return copy;
      });
    },
    [key],
  );
  return [drafts[key] ?? empty.current, update, drafts] as const;
}
