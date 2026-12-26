/** 任务工作台订阅入口。Studio 项目室直接使用共享的流客户端。 */
import { stageEvents } from '@/services/taskStageV2Api';
import { watchTasks, type TaskWatchOptions } from '@/services/platform/taskWatch';

export { parseSseChunk, watchTasks } from '@/services/platform/taskWatch';
export type { ParsedTaskSseFrame, TaskWatchOptions } from '@/services/platform/taskWatch';

/** 工作区设置事件只刷新并发统计，不混入单卡时间线。阶段变更同时影响在途数和任务详情。 */
export function watchWorkbench(options: TaskWatchOptions & {
  onCountsChanged: () => void;
  onCursor: (id: string) => void;
}) {
  const { onCountsChanged, onCursor, onEvent, ...stream } = options;
  return watchTasks({
    ...stream,
    onEvent(event, id) {
      onCursor(id);
      if (stageEvents.some(name => name === event.eventType)) onCountsChanged();
      if (event.eventType !== 'workspace.throttling.updated') onEvent(event, id);
    },
  });
}
