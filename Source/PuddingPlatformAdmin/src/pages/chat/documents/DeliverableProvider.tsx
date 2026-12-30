import { Alert, Button, Drawer, Spin } from 'antd';
import React, {
  createContext,
  lazy,
  Suspense,
  useContext,
  useEffect,
  useState,
} from 'react';
import { SideOpener } from './SideOpener';
import type { PreviewTarget } from './PreviewTarget';
export type { PreviewTarget } from './PreviewTarget';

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
  sideBySide,
  children,
}: {
  workspaceId?: string;
  sessionId?: string | null;
  /** 为真且宿主提供并排副栏时，文件链接在副栏打开而不是抽屉。 */
  sideBySide?: boolean;
  children: React.ReactNode;
}) {
  const openSide = useContext(SideOpener);
  const [selection, setSelection] = useState<{
    workspaceId?: string;
    sessionId?: string | null;
    target: PreviewTarget;
  } | null>(null);
  const open = React.useCallback(
    (target: PreviewTarget) => {
      if (sideBySide && openSide && 'path' in target && !target.rootId) {
        openSide({ path: target.path });
        return;
      }
      setSelection({ workspaceId, sessionId, target });
    },
    [workspaceId, sessionId, sideBySide, openSide],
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
