import { Alert, Button, Typography } from 'antd';
import React, { useEffect, useLayoutEffect, useRef, useState } from 'react';
import { type GitResponse, gitError, readGit } from './gitApi';

export function PhysicalPath({ path }: { path?: string }) {
  // No path inference from project settings or from a task's proposed worktree.
  if (!path) return null;
  return (
    <span className="git-path" title={path}>
      <bdi className="git-ellipsis" dir="ltr">
        {path}
      </bdi>
      <Typography.Text
        copyable={{ text: path, tooltips: ['复制本机路径', '已复制'] }}
      />
    </span>
  );
}

export function Notice({
  children,
  retry,
}: {
  children: React.ReactNode;
  retry: () => void;
}) {
  return (
    <Alert
      showIcon
      type="warning"
      message={children}
      action={
        <Button size="small" onClick={retry}>
          重试
        </Button>
      }
    />
  );
}

type Props<T> = {
  url: string;
  onBack?: () => void;
  children: (result: GitResponse<T>, retry: () => void) => React.ReactNode;
};

export function GitRead<T>(props: Props<T>) {
  // A new URL unmounts the old data, editor and note draft before the next paint.
  return <Read key={props.url} {...props} />;
}

function Read<T>({ url, children, onBack }: Props<T>) {
  const [attempt, setAttempt] = useState(0);
  const [result, setResult] = useState<GitResponse<T>>();
  const [failure, setFailure] = useState<string>();
  const retry = () => {
    setFailure(undefined);
    setResult(undefined);
    setAttempt((n) => n + 1);
  };
  useEffect(() => {
    const controller = new AbortController();
    const { signal } = controller;
    readGit<T>(url, signal)
      .then((value) => {
        if (!signal.aborted) setResult(value);
      })
      .catch((error) => {
        if (!signal.aborted) setFailure(gitError(error));
      });
    return () => controller.abort();
  }, [url, attempt]);
  if (!result?.isRepository)
    return (
      <>
        {onBack && (
          <Button type="text" onClick={onBack}>
            返回变更列表
          </Button>
        )}
        {failure || result ? (
          <Notice retry={retry}>
            {failure || '当前项目目录没有 Git 仓库，请检查工作区的项目目录。'}
          </Notice>
        ) : (
          <GitListSkeleton />
        )}
      </>
    );
  return <>{children(result, retry)}</>;
}

export function GitListSkeleton() {
  return (
    <div role="status" aria-label="正在读取仓库" className="git-skeleton">
      <i />
      <i />
      <i />
    </div>
  );
}

export function GitEmptyState({
  children,
  action,
}: {
  children: React.ReactNode;
  action: React.ReactNode;
}) {
  return (
    <div className="git-empty">
      <span>{children}</span>
      <div>{action}</div>
    </div>
  );
}

export function useWidth(drawer = false) {
  const ref = useRef<HTMLDivElement>(null);
  const [width, resize] = useState(0);
  useLayoutEffect(() => {
    const el = ref.current;
    if (!el) return;
    const container = (drawer && el.closest('.ps-files')) || el;
    const measure = () =>
      resize(container.getBoundingClientRect().width || container.clientWidth);
    measure();
    if (typeof ResizeObserver === 'undefined') return;
    const observer = new ResizeObserver(measure);
    observer.observe(container);
    return () => observer.disconnect();
  }, [drawer]);
  return { ref, width };
}
