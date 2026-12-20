import React, {
  createContext,
  lazy,
  Suspense,
  useEffect,
  useState,
} from 'react';
import { Alert, Button, Drawer, Spin } from 'antd';

export type PreviewTarget =
  | { path: string }
  | { code: string; language: string };

export const OpenDeliverable = createContext<
  ((target: PreviewTarget) => void) | null
>(null);

const PreviewDrawer = lazy(async () => {
  try {
    return process.env.NODE_ENV === 'test'
      ? (require('./PreviewDrawer') as typeof import('./PreviewDrawer'))
      : await import('./PreviewDrawer');
  } catch {
    return {
      default: ({ onClose }: { onClose: () => void }) => (
        <Drawer open onClose={onClose} title="文件预览">
          <Alert
            type="error"
            message="预览组件加载失败"
            action={
              <Button onClick={() => window.location.reload()}>刷新页面</Button>
            }
          />
        </Drawer>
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
  return (
    <OpenDeliverable.Provider value={workspaceId ? open : null}>
      {children}
      {target && workspaceId && (
        <Suspense fallback={<Spin fullscreen aria-label="正在加载预览" />}>
          <PreviewDrawer
            workspaceId={workspaceId}
            target={target}
            onClose={() => setSelection(null)}
          />
        </Suspense>
      )}
    </OpenDeliverable.Provider>
  );
}
