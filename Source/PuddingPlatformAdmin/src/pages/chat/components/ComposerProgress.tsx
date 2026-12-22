import React, { useEffect, useState } from 'react';
import { useChatStyles } from '../styles';
import type { ComposerActivity } from './composerActivity';

const SILENCE_SECONDS = 60;

interface Props {
  activity?: ComposerActivity;
  fallback: string;
  disabled: boolean;
  onStop: () => void;
  onPrepareRetry?: () => void;
}

// 仅此叶子每秒更新。父级按会话、轮次和动作重挂，输入、菜单操作不重置计时。
export default function ComposerProgress({
  activity,
  fallback,
  disabled,
  onStop,
  onPrepareRetry,
}: Props) {
  const { styles } = useChatStyles();
  const [mounted] = useState(Date.now);
  const [now, setNow] = useState(mounted);
  const [signal, setSignal] = useState({
    progress: activity?.progress,
    at: Math.min(mounted, activity?.updated || mounted),
  });
  // 流式增量可能沿用上一事件的时间戳。只在看到新进展时刷新等待时长。
  useEffect(() => {
    const seen = Date.now();
    setSignal((prev) =>
      prev.progress === activity?.progress
        ? prev
        : { progress: activity?.progress, at: seen },
    );
  }, [activity?.progress]);
  useEffect(() => {
    const timer = window.setInterval(() => setNow(Date.now()), 1000);
    return () => window.clearInterval(timer);
  }, []);
  const since = Math.min(activity?.since || mounted, mounted);
  const seconds = (time: number) =>
    Math.max(0, Math.floor((now - time) / 1000));
  const quiet = seconds(
    Math.max(signal.at, Math.min(now, activity?.updated || 0)),
  );
  const stalled = !activity?.waiting && quiet >= SILENCE_SECONDS;

  return (
    <div className={styles.composerProgress}>
      <strong role="status">{activity?.action || fallback}</strong>
      <span role="timer">已耗时 {seconds(since)} 秒</span>
      {stalled ? (
        <>
          <span role="alert">暂未收到新进展</span>
          <span>已等待 {quiet} 秒</span>
          <button type="button" disabled={disabled} onClick={onStop}>
            取消本轮
          </button>
          {onPrepareRetry && (
            <>
              <button
                type="button"
                disabled={disabled}
                onClick={onPrepareRetry}
              >
                取消并准备重试
              </button>
              <span>仅填回原文，确认已停止后再发送</span>
            </>
          )}
        </>
      ) : activity?.updated ? (
        <span>最近进展 {quiet} 秒前</span>
      ) : null}
    </div>
  );
}
