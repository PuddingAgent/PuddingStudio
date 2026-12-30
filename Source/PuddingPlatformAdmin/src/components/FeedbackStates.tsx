import { Alert, Button, Skeleton as AntSkeleton } from 'antd';
import React from 'react';

export function Skeleton({
  label,
  rows = 3,
  className,
}: {
  label: string;
  rows?: number;
  className?: string;
}) {
  return (
    <div role="status" aria-label={label} className={className}>
      <AntSkeleton active paragraph={{ rows }} title={false} />
    </div>
  );
}

// 正常空集无需警告图标。调用者必须给出下一步操作。
export function EmptyState({
  children,
  action,
  className,
}: {
  children: React.ReactNode;
  action: React.ReactElement;
  className?: string;
}) {
  return (
    <div
      className={className}
      style={{ textAlign: 'center', overflowWrap: 'anywhere', minWidth: 0 }}
    >
      <div style={{ marginBottom: 8 }}>{children}</div>
      <div>{action}</div>
    </div>
  );
}

export function ErrorAlert({
  children,
  retry,
  description,
}: {
  children: React.ReactNode;
  retry: () => void;
  description?: React.ReactNode;
}) {
  return (
    <Alert
      showIcon
      type="error"
      style={{ flexWrap: 'wrap', gap: 8, overflowWrap: 'anywhere' }}
      message={children}
      description={description}
      action={
        <Button size="small" onClick={retry}>
          重试
        </Button>
      }
    />
  );
}
