import { useCallback, useEffect, useRef, useState } from 'react';
import type { useTaskCatalog } from '@/components/tasks/useTaskCatalog';
import type { InboxReview } from '@/components/tasks/useTaskInbox';
import { getTask } from '@/services/platform/api';
import { watchWorkbench } from './api';
import { parseTaskError, type BatchUpdateTaskItem, type TaskDto, type TaskEventWatchEvent } from './types';

const WATCH_CURSOR_PREFIX = 'pudding:taskWatchId:';
const MAX_EVENTS_PER_TASK = 200;

type Catalog = ReturnType<typeof useTaskCatalog>;

// The panel is keyed by workspace and entry. Keep one subscription across selection changes.
export function useTaskSync(
  workspaceId: string,
  { catalog: { page }, reloadTasks, invalidate }: Pick<Catalog, 'catalog' | 'reloadTasks' | 'invalidate'>,
) {
  const [dagRevision, setDagRevision] = useState(0);
  const [throttleRevision, setThrottleRevision] = useState(0);
  const [selectedTask, setSelectedTask] = useState<TaskDto | null>(null);
  // Only a new selection replaces the clicked request. Catalog and event updates refresh the task alone.
  const [review, setReview] = useState<InboxReview>();
  const selectTask = useCallback((task: TaskDto | null, request?: InboxReview) => {
    setReview(request);
    setSelectedTask(task);
  }, []);
  const [eventsByTask, setEventsByTask] = useState<
    Record<string, TaskEventWatchEvent[]>
  >({});

  const selectedId = useRef<string | undefined>(undefined);
  useEffect(() => { selectedId.current = selectedTask?.taskId; }, [selectedTask?.taskId]);

  // Only a fresh catalog can determine membership and totals after a write or SSE event.
  useEffect(() => {
    if (!page) return;
    setSelectedTask(current => current && (page.items.find(item =>
      item.taskId === current.taskId && item.version >= current.version) ?? current));
  }, [page]);

  const refreshDetails = useCallback(async (taskId: string) => {
    if (selectedId.current !== taskId) return;
    try {
      const task = await getTask(workspaceId, taskId);
      setSelectedTask(current => current?.taskId === taskId && current.version <= task.version
        ? { ...task, endOutcome: task.endOutcome ?? (current.version === task.version ? current.endOutcome : undefined) }
        : current);
    } catch (error) {
      if (parseTaskError(error).httpStatus === 404)
        setSelectedTask(current => current?.taskId === taskId ? null : current);
    }
  }, [workspaceId]);

  const reconcileTask = useCallback((taskId: string) => {
    reloadTasks();
    void refreshDetails(taskId);
  }, [reloadTasks, refreshDetails]);

  useEffect(() => {
    if (!workspaceId) return;
    let timer: number | undefined;
    let detailId: string | undefined;
    const controller = new AbortController();
    const cursorKey = `${WATCH_CURSOR_PREFIX}${workspaceId}`;
    const stored = localStorage.getItem(cursorKey) ?? '0';

    watchWorkbench({
      workspaceId,
      afterId: stored,
      signal: controller.signal,
      onCursor: id => localStorage.setItem(cursorKey, id),
      onCountsChanged: () => setThrottleRevision(n => n + 1),
      onEvent: event => {
        if (event.taskId && event.sequence > 0) setEventsByTask((prev) => {
          const list = [
            ...(prev[event.taskId] ?? []),
            event,
          ].sort((a, b) => a.sequence - b.sequence);
          return {
            ...prev,
            [event.taskId]: list.slice(-MAX_EVENTS_PER_TASK),
          };
        });
        if (event.taskId === selectedId.current) detailId = event.taskId;
        if (timer === undefined) timer = window.setTimeout(() => {
          timer = undefined;
          invalidate();
          setDagRevision(n => n + 1);
          if (detailId) void refreshDetails(detailId);
          detailId = undefined;
        }, 500);
      },
    }).catch(() => {
      /* HTTP 400/401/403/404/409 不重连，静默停止 */
    });

    return () => {
      controller.abort();
      window.clearTimeout(timer);
    };
  }, [workspaceId, invalidate, refreshDetails]);

  const handleSaved = useCallback((task: TaskDto) => {
    setDagRevision(n => n + 1);
    reloadTasks();
    setSelectedTask(current => current?.taskId === task.taskId && task.version >= current.version ? task : current);
  }, [reloadTasks]);

  const handleDeleted = useCallback((taskId: string) => {
    reloadTasks();
    setSelectedTask(current => current?.taskId === taskId ? null : current);
  }, [reloadTasks]);

  const refreshList = useCallback(() => {
    reloadTasks();
    if (selectedId.current) void refreshDetails(selectedId.current);
  }, [reloadTasks, refreshDetails]);

  const refreshDag = useCallback(() => {
    setDagRevision(n => n + 1);
    reloadTasks();
  }, [reloadTasks]);

  const afterBatchRemove = useCallback((succeededIds: string[]) => {
    const ids = new Set(succeededIds);
    reloadTasks();
    setSelectedTask((current) =>
      current && ids.has(current.taskId) ? null : current,
    );
  }, [reloadTasks]);

  const afterBatchStatus = useCallback((results: BatchUpdateTaskItem[]) => {
    // A conflict or a lost response also invalidates the versions shown on the board.
    reloadTasks();
    setDagRevision(n => n + 1);
    const current = selectedId.current;
    if (current && results.some(item => item.taskId === current)) void refreshDetails(current);
  }, [reloadTasks, refreshDetails]);

  const selectedEvents = selectedTask
    ? eventsByTask[selectedTask.taskId] ?? []
    : [];

  return {
    selectedTask, setSelectedTask: selectTask, selectedEvents, dagRevision, throttleRevision,
    review: selectedTask ? review : undefined,
    clearReview: () => setReview(current => current === review ? undefined : current),
    refreshList, refreshDag, reconcileTask, handleSaved, handleDeleted,
    afterBatchRemove, afterBatchStatus,
  };
}
