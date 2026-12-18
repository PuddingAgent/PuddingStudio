import type {
  ListTasksParams,
  TaskDto,
  TaskPageDto,
  TaskStatusWire,
} from '../../workspace-tasks/types';
import { endedTask } from './taskProgress';

/** 聊天「任务管理」列表分桶游标分页默认页大小。 */
export const TASK_LIST_PAGE_SIZE = 50;

export type TaskListBucketKind = 'active' | 'ended';

export interface TaskQueryBucket {
  readonly key: string;
  readonly params: Pick<ListTasksParams, 'status' | 'boardColumn'>;
  readonly statuses: readonly TaskStatusWire[];
}

/**
 * 「当前」分桶（非已结束 9 态）：
 * 复用后端 boardColumn 过滤（与 9 个活跃 status 精确一一对应，仅 4 路查询），
 * 并将需要优先关注的 Failed/InProgress/Todo 置于 Backlog 之前。
 */
export const ACTIVE_TASK_BUCKETS: readonly TaskQueryBucket[] = [
  { key: 'Failed', params: { boardColumn: 'Failed' }, statuses: ['Failed'] },
  {
    key: 'InProgress',
    params: { boardColumn: 'InProgress' },
    statuses: ['InProgress', 'Blocked'],
  },
  {
    key: 'Todo',
    params: { boardColumn: 'Todo' },
    statuses: ['Ready', 'Deferred', 'Reserved', 'Assigned', 'NeedsReview'],
  },
  {
    key: 'Backlog',
    params: { boardColumn: 'Backlog' },
    statuses: ['Backlog'],
  },
];

/**
 * 「已结束」分桶（4 个终态）：
 * Closed/Cancelled/Archived 不占看板五列，因此按 status 分别游标分页查询。
 */
export const ENDED_TASK_BUCKETS: readonly TaskQueryBucket[] = [
  {
    key: 'Completed',
    params: { status: 'Completed' },
    statuses: ['Completed'],
  },
  { key: 'Closed', params: { status: 'Closed' }, statuses: ['Closed'] },
  {
    key: 'Cancelled',
    params: { status: 'Cancelled' },
    statuses: ['Cancelled'],
  },
  {
    key: 'Archived',
    params: { status: 'Archived' },
    statuses: ['Archived'],
  },
];

export interface BucketCursorState {
  key: string;
  cursor: string | null;
  hasMore: boolean;
  totalCount: number;
  initialized: boolean;
  seenCursors: string[];
}

export interface TaskSliceState {
  items: TaskDto[];
  buckets: BucketCursorState[];
  totalCount: number;
  hasMore: boolean;
  loaded: boolean;
  loading: boolean;
  loadingMore: boolean;
  failed: boolean;
}

export type TaskPageFetcher = (
  params: ListTasksParams,
) => Promise<TaskPageDto>;

export function bucketsForKind(
  kind: TaskListBucketKind,
): readonly TaskQueryBucket[] {
  return kind === 'ended' ? ENDED_TASK_BUCKETS : ACTIVE_TASK_BUCKETS;
}

export function createEmptySlice(kind: TaskListBucketKind): TaskSliceState {
  return {
    items: [],
    buckets: bucketsForKind(kind).map((bucket) => ({
      key: bucket.key,
      cursor: null,
      hasMore: false,
      totalCount: 0,
      initialized: false,
      seenCursors: [],
    })),
    totalCount: 0,
    hasMore: false,
    loaded: false,
    loading: false,
    loadingMore: false,
    failed: false,
  };
}

function dedupeTasks(items: TaskDto[]): TaskDto[] {
  const seen = new Set<string>();
  const out: TaskDto[] = [];
  for (const item of items) {
    if (seen.has(item.taskId)) continue;
    seen.add(item.taskId);
    out.push(item);
  }
  return out;
}

function resolveBucketResponse(
  bucket: TaskQueryBucket,
  page: TaskPageDto,
): { matched: TaskDto[]; totalCount: number; nextCursor: string | null } {
  const rawItems = Array.isArray(page.items) ? page.items : [];
  const matched = rawItems.filter((task) =>
    bucket.statuses.includes(task.status),
  );
  const rawCursor = page.nextCursor || null;

  // 若上游返回了非空数据但全部不属于本桶状态（例如未区分筛选参数的 mock 或脏数据），
  // 则本桶记 0 且停止翻页，避免重复累加总数或死循环。
  if (rawItems.length > 0 && matched.length === 0) {
    return { matched: [], totalCount: 0, nextCursor: null };
  }

  let totalCount: number;
  if (rawItems.length > 0 && matched.length < rawItems.length && !rawCursor) {
    totalCount = matched.length;
  } else if (typeof page.totalCount === 'number' && page.totalCount >= 0) {
    totalCount = page.totalCount;
  } else {
    totalCount = matched.length;
  }

  return {
    matched,
    totalCount,
    nextCursor: rawCursor,
  };
}

function sumTotal(buckets: readonly BucketCursorState[]): number {
  return buckets.reduce((acc, b) => acc + Math.max(0, b.totalCount), 0);
}

/**
 * 轻量探测分片总数（每桶仅取 limit: 1，不把条目注入渲染列表），
 * 用于在未切到「已结束」tab 前就能展示准确的服务端 totalCount。
 */
export async function probeSliceCounts(
  kind: TaskListBucketKind,
  fetcher: TaskPageFetcher,
): Promise<TaskSliceState> {
  const defs = bucketsForKind(kind);
  const buckets = await Promise.all(
    defs.map(async (bucket): Promise<BucketCursorState> => {
      const page = await fetcher({ ...bucket.params, limit: 1 });
      const { totalCount } = resolveBucketResponse(bucket, page);
      return {
        key: bucket.key,
        cursor: null,
        hasMore: totalCount > 0,
        totalCount,
        initialized: false,
        seenCursors: [],
      };
    }),
  );
  const totalCount = sumTotal(buckets);
  return {
    items: [],
    buckets,
    totalCount,
    hasMore: buckets.some((b) => b.hasMore),
    loaded: false,
    loading: false,
    loadingMore: false,
    failed: false,
  };
}

/**
 * 分桶游标分页：
 * - mode='reset'：拉取首页（最多 pageSize 条），装满后其余未访问桶并行 limit:1 补齐 totalCount；
 * - mode='more'：沿第一个仍有 hasMore 的桶继续用 cursor 拉取下一页（最多追加 pageSize 条）。
 */
export async function fetchSlicePage(
  kind: TaskListBucketKind,
  prev: TaskSliceState,
  fetcher: TaskPageFetcher,
  options: { mode: 'reset' | 'more'; pageSize?: number },
): Promise<TaskSliceState> {
  const pageSize = options.pageSize ?? TASK_LIST_PAGE_SIZE;
  const defs = bucketsForKind(kind);

  if (options.mode === 'more' && prev.loaded && !prev.hasMore) {
    return { ...prev, loading: false, loadingMore: false, failed: false };
  }

  const nextBuckets: BucketCursorState[] =
    options.mode === 'reset'
      ? defs.map((bucket) => ({
          key: bucket.key,
          cursor: null,
          hasMore: true,
          totalCount: 0,
          initialized: false,
          seenCursors: [],
        }))
      : prev.buckets.map((b) => ({
          ...b,
          seenCursors: [...b.seenCursors],
        }));

  const collected: TaskDto[] =
    options.mode === 'reset' ? [] : [...prev.items];
  const existingIds = new Set(collected.map((t) => t.taskId));
  let remaining = pageSize;

  for (let i = 0; i < defs.length; i += 1) {
    const def = defs[i];
    const state = nextBuckets[i];

    if (options.mode === 'more' && !state.hasMore) {
      continue;
    }

    if (remaining <= 0) {
      if (options.mode === 'reset') {
        const restDefs = defs.slice(i);
        const probed = await Promise.all(
          restDefs.map(async (bucket): Promise<BucketCursorState> => {
            const page = await fetcher({ ...bucket.params, limit: 1 });
            const { totalCount } = resolveBucketResponse(bucket, page);
            return {
              key: bucket.key,
              cursor: null,
              hasMore: totalCount > 0,
              totalCount,
              initialized: false,
              seenCursors: [],
            };
          }),
        );
        for (let offset = 0; offset < probed.length; offset += 1) {
          nextBuckets[i + offset] = probed[offset];
        }
      }
      break;
    }

    const requestCursor = state.initialized
      ? state.cursor || undefined
      : undefined;
    const page = await fetcher({
      ...def.params,
      limit: remaining,
      cursor: requestCursor,
    });
    const { matched, totalCount, nextCursor } = resolveBucketResponse(
      def,
      page,
    );

    if (nextCursor && state.seenCursors.includes(nextCursor)) {
      throw new Error('Duplicate cursor');
    }

    let added = 0;
    for (const item of matched) {
      if (existingIds.has(item.taskId)) continue;
      existingIds.add(item.taskId);
      collected.push(item);
      added += 1;
    }
    remaining = Math.max(0, remaining - added);

    const hasMore =
      nextCursor !== null && (page.items?.length ?? 0) > 0 && matched.length > 0;
    nextBuckets[i] = {
      key: def.key,
      cursor: hasMore ? nextCursor : null,
      hasMore,
      totalCount,
      initialized: true,
      seenCursors:
        hasMore && nextCursor
          ? [...state.seenCursors, nextCursor]
          : state.seenCursors,
    };
  }

  const totalCount = sumTotal(nextBuckets);
  return {
    items: dedupeTasks(collected),
    buckets: nextBuckets,
    totalCount,
    hasMore: nextBuckets.some((b) => b.hasMore),
    loaded: true,
    loading: false,
    loadingMore: false,
    failed: false,
  };
}

/**
 * 将单条更新/新建/归档后的任务同步到 active/ended 两个分片，
 * 同时保持 totalCount 与分片归属一致。
 */
export function upsertTaskIntoSlices(
  slices: { active: TaskSliceState; ended: TaskSliceState },
  task: TaskDto,
): { active: TaskSliceState; ended: TaskSliceState } {
  const belongsToEnded = endedTask(task.status);
  const inActive = slices.active.items.some((t) => t.taskId === task.taskId);
  const inEnded = slices.ended.items.some((t) => t.taskId === task.taskId);

  const updateSlice = (
    slice: TaskSliceState,
    shouldContain: boolean,
    wasContained: boolean,
  ): TaskSliceState => {
    if (shouldContain) {
      if (wasContained) {
        return {
          ...slice,
          items: slice.items.map((t) => (t.taskId === task.taskId ? task : t)),
        };
      }
      return {
        ...slice,
        items: [task, ...slice.items],
        totalCount: slice.totalCount + 1,
      };
    }
    if (!wasContained) return slice;
    return {
      ...slice,
      items: slice.items.filter((t) => t.taskId !== task.taskId),
      totalCount: Math.max(0, slice.totalCount - 1),
    };
  };

  return {
    active: updateSlice(slices.active, !belongsToEnded, inActive),
    ended: updateSlice(slices.ended, belongsToEnded, inEnded),
  };
}

/**
 * 从 active/ended 分片中本地移除已删除的任务，并同步递减对应分片 totalCount。
 */
export function removeTasksFromSlices(
  slices: { active: TaskSliceState; ended: TaskSliceState },
  taskIds: readonly string[],
): { active: TaskSliceState; ended: TaskSliceState } {
  if (!taskIds.length) return slices;
  const idSet = new Set(taskIds);
  const prune = (slice: TaskSliceState): TaskSliceState => {
    const nextItems = slice.items.filter((t) => !idSet.has(t.taskId));
    const removed = slice.items.length - nextItems.length;
    if (removed === 0) return slice;
    return {
      ...slice,
      items: nextItems,
      totalCount: Math.max(0, slice.totalCount - removed),
    };
  };
  return {
    active: prune(slices.active),
    ended: prune(slices.ended),
  };
}
