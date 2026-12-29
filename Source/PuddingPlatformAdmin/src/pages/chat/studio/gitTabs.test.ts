import {
  emptyDeck,
  closePages,
  visit,
  pinPage,
  pageKey,
  type Page,
} from './tabModel';

const source = visit(emptyDeck, { kind: 'detail', taskId: 'task' });
const file = {
  kind: 'git-diff',
  workspaceId: 'w',
  rootId: 'root',
  mode: 'unstaged',
  path: 'src/a.ts',
  preview: true,
} as const;
const next = { ...file, path: 'src/b.ts' };

it('单击替换预览，关闭回到任务来源，恢复仍只有一个预览', () => {
  const open = visit(visit(source, file), next);
  expect(open.items.map((t) => t.key)).toEqual(['task:task', pageKey(next)]);
  expect(open.recent).toEqual([pageKey(next), 'task:task']);
  const closed = closePages(open, [pageKey(next)]);
  expect(closed.recent[0]).toBe('task:task');
  const restored = visit(visit(closed, file), closed.closed[0].page);
  expect(restored.items).toEqual(open.items);
  expect(restored.closed).toHaveLength(0);
});
it('双击或固定后保留原标签，再次单击同文件不会退回预览', () => {
  const preview = visit(source, file);
  for (const deck of [
    visit(preview, { ...file, preview: false }),
    pinPage(preview, pageKey(file)),
  ]) {
    const changed = visit(visit(deck, file), next);
    expect(changed.items).toHaveLength(3);
    expect(
      changed.items.find((t) => t.key === pageKey(file))?.page,
    ).toMatchObject({ preview: false });
    expect(changed.recent[0]).toBe(pageKey(next));
  }
});
it('同名文件按工作区、根、工作树、模式、基线和版本分别去重', () => {
  const pages: Page[] = [
    file,
    { ...file, workspaceId: 'other' },
    { ...file, rootId: 'r2' },
    { ...file, worktreeId: 'linked' },
    { ...file, mode: 'staged' },
    { ...file, mode: 'range', baseCommit: 'a', headCommit: 'b' },
    { ...file, mode: 'range', baseCommit: 'a', headCommit: 'c' },
    { ...file, mode: 'range', baseCommit: 'd', headCommit: 'b' },
  ];
  expect(new Set(pages.map(pageKey)).size).toBe(pages.length);
  expect(visit(visit(source, file), file).items).toHaveLength(2);
});
