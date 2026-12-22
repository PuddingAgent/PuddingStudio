import { useEffect, useReducer, useState } from 'react';

const readiness = {
  checking: {
    label: '检查中',
    caption: '正在检查对话服务。',
    color: 'var(--pudding-chat-text-muted)',
  },
  ready: {
    label: '就绪',
    caption: '对话服务已通过就绪检查。',
    color: 'var(--pudding-chat-success)',
  },
  unavailable: {
    label: '未就绪',
    caption: '对话服务暂不可用，请稍后重试。',
    color: 'var(--pudding-chat-danger)',
  },
  unknown: {
    label: '无法确认',
    caption: '检查失败，请检查连接后重试。',
    color: 'var(--pudding-status-warning)',
  },
};

export function useCoreReadiness() {
  const [status, setStatus] = useState<keyof typeof readiness>('checking');
  const [revision, refresh] = useReducer((n) => n + 1, 0);

  useEffect(() => {
    const controller = new AbortController();
    setStatus('checking');
    const timeout = window.setTimeout(() => {
      controller.abort();
      setStatus('unknown');
    }, 5000);

    async function check() {
      try {
        const response = await fetch('/health/ready', {
          signal: controller.signal,
          cache: 'no-store',
        });
        const data = await response.json();
        if (controller.signal.aborted) return;
        if (response.status === 200 && data?.status === 'ready')
          setStatus('ready');
        else if (data?.status === 'not_ready') setStatus('unavailable');
        else setStatus('unknown');
      } catch {
        if (!controller.signal.aborted) setStatus('unknown');
      } finally {
        window.clearTimeout(timeout);
      }
    }

    void check();
    const timer = window.setInterval(() => {
      if (!document.hidden) refresh();
    }, 60000);
    return () => {
      controller.abort();
      window.clearTimeout(timeout);
      window.clearInterval(timer);
    };
  }, [revision]);

  return { ...readiness[status], checking: status === 'checking', refresh };
}
