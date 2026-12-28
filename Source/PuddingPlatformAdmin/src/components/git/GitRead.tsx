import { Alert, Button, Spin, Typography } from 'antd';
import React, { useEffect, useState } from 'react';
import { type GitResponse, gitError, readGit } from './gitApi';

export function PhysicalPath({ path }: { path?: string }) {
  // No path inference from project settings or from a task's proposed worktree.
  if (!path) return null;
  return (
    <Typography.Text
      copyable={{ text: path, tooltips: ['复制本机路径', '已复制'] }}
    >
      {path}
    </Typography.Text>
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
      type="info"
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
  children: (result: GitResponse<T>, retry: () => void) => React.ReactNode;
};

export function GitRead<T>(props: Props<T>) {
  // A new URL unmounts the old data, editor and note draft before the next paint.
  return <Read key={props.url} {...props} />;
}

function Read<T>({ url, children }: Props<T>) {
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
  if (failure) return <Notice retry={retry}>{failure}</Notice>;
  if (!result) return <Spin aria-label="正在读取仓库" />;
  if (!result.isRepository)
    return (
      <Notice retry={retry}>
        当前项目目录没有 Git 仓库，请检查工作区的项目目录。
      </Notice>
    );
  return <>{children(result, retry)}</>;
}
