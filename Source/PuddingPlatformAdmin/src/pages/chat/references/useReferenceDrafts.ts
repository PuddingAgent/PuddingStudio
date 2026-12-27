import { useCallback, useMemo, useRef, useState } from 'react';
import { addReference, type DraftReference } from './referenceDrafts';

const EMPTY: DraftReference[] = [];

/** 按对话草稿范围保存引用芯片；切换标签或对话时各自保留，互不串用。 */
export function useReferenceDrafts() {
  const [drafts, setDrafts] = useState<Record<string, DraftReference[]>>({});
  const latest = useRef(drafts);
  const commit = useCallback((next: Record<string, DraftReference[]>) => {
    latest.current = next;
    setDrafts(next);
  }, []);

  const list = useCallback((scope: string) => drafts[scope] ?? EMPTY, [drafts]);
  const add = useCallback(
    (scope: string, item: DraftReference): boolean => {
      const result = addReference(latest.current[scope] ?? EMPTY, item);
      if (result.added) commit({ ...latest.current, [scope]: result.list });
      return result.added;
    },
    [commit],
  );
  const replace = useCallback(
    (scope: string, items: DraftReference[]) => {
      const next = { ...latest.current };
      if (items.length) next[scope] = items;
      else delete next[scope];
      commit(next);
    },
    [commit],
  );
  // 发送期间新增或重新编辑的材料属于下一份草稿。
  const consume = useCallback(
    (scope: string, sent: DraftReference[]) => {
      const current = latest.current[scope];
      if (current)
        replace(
          scope,
          current.filter((item) => !sent.includes(item)),
        );
    },
    [replace],
  );
  const remove = useCallback(
    (scope: string, id: string) =>
      replace(
        scope,
        (latest.current[scope] ?? EMPTY).filter((i) => i.id !== id),
      ),
    [replace],
  );
  const clear = useCallback((scope: string) => replace(scope, []), [replace]);
  const count = useCallback(
    (scope: string) => drafts[scope]?.length ?? 0,
    [drafts],
  );

  return useMemo(
    () => ({ drafts, list, add, replace, consume, remove, clear, count }),
    [drafts, list, add, replace, consume, remove, clear, count],
  );
}

export type ReferenceDrafts = ReturnType<typeof useReferenceDrafts>;
