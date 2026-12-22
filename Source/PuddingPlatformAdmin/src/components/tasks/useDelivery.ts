import { useEffect, useState } from 'react';
import type { Delivery, TaskPosts } from './taskPosts';

export function useDelivery(api: Pick<TaskPosts, "delivery">, task: { taskId: string; version: number }, full: boolean, revision: number) {
  const [result, setResult] = useState<{
    api: Pick<TaskPosts, "delivery">;
    version: number;
    full: boolean;
    data?: Delivery;
  }>();
  const { taskId, version } = task;
  useEffect(() => {
    let live = true;
    let timer: number;
    const read = async () => {
      try {
        const data = await api.delivery(full);
        if (
          data?.taskId !== taskId ||
          data.taskVersion !== version ||
          !Array.isArray(data.checks) ||
          !Array.isArray(data.requests) ||
          (full && !Array.isArray(data.posts))
        )
          throw new Error('Incomplete delivery');
        if (live) setResult({ api, version, full, data });
      } catch {
        if (live) setResult({ api, version, full });
      } finally {
        if (live) timer = window.setTimeout(read, 15000);
      }
    };
    void read();
    return () => {
      live = false;
      window.clearTimeout(timer);
    };
  }, [api, taskId, version, full, revision]);
  const current =
    result?.api === api && result.version === version && result.full === full ? result : undefined;
  return { delivery: current?.data, failed: !!current && !current.data?.isComplete };
}

export function checkProgress(data?: Delivery) {
  if (!data?.isComplete) return '验收进度待核实';
  if (!data.checks.length) return '暂无本版检查报告';
  return data.checks.filter((c) => c.passed).length + '/' + data.checks.length + ' 项已通过检查';
}
