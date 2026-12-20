import React, {
  createContext,
  lazy,
  Suspense,
  useEffect,
  useState,
} from 'react';
import { Alert, Button, Drawer, Spin, Typography } from 'antd';

export type PreviewTarget =
  | { path: string }
  | { code: string; language: string };

export const OpenDeliverable = createContext<
  ((target: PreviewTarget) => void) | null
>(null);

const PreviewContent = lazy(async () => {
  try {
    return process.env.NODE_ENV === 'test'
      ? (require('./PreviewContent') as typeof import('./PreviewContent'))
      : await import('./PreviewContent');
  } catch {
    return {
      default: () => (
        <Alert
          type="error"
          message="预览组件加载失败"
          action={
            <Button onClick={() => window.location.reload()}>刷新页面</Button>
          }
        />
      ),
    };
  }
});

/** 单个 Drawer 独立于虚拟化行，打开或关闭不让整段历史重新解析。 */
export function DeliverableProvider({
  workspaceId,
  sessionId,
  children,
}: {
  workspaceId?: string;
  sessionId?: string | null;
  children: React.ReactNode;
}) {
  const [selection, setSelection] = useState<{
    workspaceId?: string;
    sessionId?: string | null;
    target: PreviewTarget;
  } | null>(null);
  const open = React.useCallback(
    (target: PreviewTarget) => {
      setSelection({ workspaceId, sessionId, target });
    },
    [workspaceId, sessionId],
  );
  const target =
    selection?.workspaceId === workspaceId && selection?.sessionId === sessionId
      ? selection?.target
      : undefined;
  useEffect(() => setSelection(null), [workspaceId, sessionId]);
  const path = target && 'path' in target ? target.path : undefined;
  return (
    <OpenDeliverable.Provider value={workspaceId ? open : null}>
      {children}
      {target && workspaceId && (
        <Drawer
          open
          placement="right"
          width="min(760px, 100vw)"
          title={
            <div style={{ overflowWrap: 'anywhere' }}>{path ?? '代码片段'}</div>
          }
          extra={
            path && (
              <Typography.Text copyable={{ text: path }}>
                复制路径
              </Typography.Text>
            )
          }
          onClose={() => setSelection(null)}
        >
          <Suspense fallback={<Spin aria-label="正在加载预览" />}>
            <PreviewContent
              key={path}
              workspaceId={workspaceId}
              target={target}
            />
          </Suspense>
        </Drawer>
      )}
    </OpenDeliverable.Provider>
  );
}
