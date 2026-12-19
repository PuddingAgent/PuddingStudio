import {
  TAB_MAX_WIDTH,
  TAB_MIN_WIDTH,
  closePages,
  emptyDeck,
  estimateTabWidth,
  movePage,
  pinPage,
  visit,
  visibleKeys,
  type Page,
} from './tabModel';
const pages: Page[] = [
  { kind: 'chat', agentId: 'a' },
  { kind: 'tasks' },
  { kind: 'detail', taskId: 't', runId: 'r' },
  { kind: 'workflows' },
];
const deck = pages.reduce(visit, emptyDeck);
it('载入时临时的空对话不进入最近关闭', () => {
  const loading = visit(emptyDeck, { kind: 'chat' });
  expect(closePages(visit(loading, pages[0]), ['agent:']).closed).toEqual([]);
});
it('同一任务或智能体复用标签，历史会话单独保留', () => {
  const next = visit(
    visit(deck, { kind: 'detail', taskId: 't', nodeId: '2' }),
    pages[0],
  );
  expect(next.items).toHaveLength(4);
  expect(next.recent).toEqual(['agent:a', 'task:t', 'workflows', 'tasks']);
  expect(
    visit(next, { kind: 'chat', agentId: 'a', session: 'h' }).items,
  ).toHaveLength(5);
});
it('关闭当前标签后回到最近访问项，恢复不重复，固定项不能被批量关闭', () => {
  const open = visit(pinPage(deck, 'tasks'), pages[0]);
  const next = closePages(open, ['agent:a', 'tasks']);
  expect(next.recent[0]).toBe('workflows');
  expect(next.items[0].key).toBe('tasks');
  expect(visit(next, next.closed[0].page).closed).toEqual([]);
  expect(closePages(visit(emptyDeck, pages[1]), ['tasks']).items).toHaveLength(
    1,
  );
});
it('溢出时优先当前、固定和最近访问，不破坏拖动顺序', () => {
  const next = pinPage(deck, 'agent:a');
  expect(movePage(next, 'tasks', 'agent:a')).toBe(next);
  const moved = movePage(next, 'task:t', 'tasks');
  expect(moved.items.map((t) => t.key)).toEqual([
    'agent:a',
    'task:t',
    'tasks',
    'workflows',
  ]);
  expect([...visibleKeys(moved, [80, 120, 100, 100], 182)]).toEqual([
    'workflows',
    'agent:a',
  ]);
  expect([...visibleKeys(moved, [80, 120, 100, 100], 30)]).toEqual([
    'workflows',
  ]);
  expect(visibleKeys(moved, [80, 120, 100, 100], 410).size).toBe(4);
});
it('标签宽度受最小宽度与最大宽度约束', () => {
  expect(estimateTabWidth('鲸鲸')).toBe(TAB_MIN_WIDTH);
  expect(estimateTabWidth('')).toBe(TAB_MIN_WIDTH);
  const medium = estimateTabWidth('反重力 助手');
  expect(medium).toBeGreaterThan(TAB_MIN_WIDTH);
  expect(medium).toBeLessThan(TAB_MAX_WIDTH);
  expect(estimateTabWidth('这是一个非常非常非常长的标签页标题名称测试')).toBe(
    TAB_MAX_WIDTH,
  );
});
