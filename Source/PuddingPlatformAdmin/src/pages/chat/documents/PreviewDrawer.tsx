import {
  CloseOutlined,
  FullscreenExitOutlined,
  FullscreenOutlined,
  LayoutOutlined,
} from '@ant-design/icons';
import { Button, Drawer } from 'antd';
import { createStyles } from 'antd-style';
import React, { useEffect, useId, useState } from 'react';
import { MOBILE_BREAKPOINT } from '@/utils/viewport';
import { SidePanelResizer } from '../components/SidePanelResizer';
import { clampWidth } from '../sideArtifact/sidePanelSizing';
import type { PreviewTarget } from './DeliverableProvider';
import PreviewContent from './PreviewContent';

const widthKey = 'pudding.chat.deliverablePreviewWidth';

function readWidth() {
  try {
    const value = Number(localStorage.getItem(widthKey));
    return Number.isFinite(value) && value > 0 ? value : undefined;
  } catch {
    return undefined;
  }
}

const useStyles = createStyles(({ css, token }) => ({
  handle: css`
    position: absolute;
    inset: 0 auto 0 0;
    height: 100%;
    z-index: 10;
    &::after {
      content: '';
      position: absolute;
      left: 1px;
      top: calc(50% - 24px);
      width: 3px;
      height: 48px;
      border-radius: 3px;
      background: ${token.colorTextQuaternary};
    }
    &:is(:hover, :active, :focus-visible)::after {
      background: ${token.colorPrimary};
    }
  `,
}));

export default function PreviewDrawer({
  workspaceId,
  target,
  onClose,
}: {
  workspaceId: string;
  target: PreviewTarget;
  onClose: () => void;
}) {
  const { styles } = useStyles();
  const titleId = useId();
  const [viewport, setViewport] = useState(() => window.innerWidth);
  const [preferred, setPreferred] = useState(readWidth);
  const [full, setFull] = useState(false);
  useEffect(() => {
    const resize = () => setViewport(window.innerWidth);
    window.addEventListener('resize', resize);
    return () => window.removeEventListener('resize', resize);
  }, []);

  // 小窗口直接铺满。窗口临时缩小和全屏都不覆盖上次手动选择的宽度。
  const compact = viewport < MOBILE_BREAKPOINT;
  const range = {
    min: 480,
    max: viewport - 48,
    initial: Math.min(
      viewport - 48,
      1280,
      Math.max(900, Math.round(viewport * 0.6)),
    ),
  };
  const width =
    compact || full ? viewport : clampWidth(preferred ?? range.initial, range);
  const commit = (value: number) => {
    try {
      localStorage.setItem(widthKey, String(value));
    } catch {
      // 存储不可用时仍可在当前抽屉内调宽。
    }
  };
  const toggleLabel = full ? '退出全屏' : '全屏';
  return (
    <Drawer
      open
      closable={false}
      aria-labelledby={titleId}
      width={width}
      styles={{
        body: { padding: 0, overflow: 'hidden' },
        wrapper: { transitionProperty: 'transform' },
      }}
      onClose={onClose}
    >
      {!compact && !full && (
        <SidePanelResizer
          className={styles.handle}
          range={range}
          width={width}
          onWidthChange={setPreferred}
          onCommit={commit}
        />
      )}
      <PreviewContent
        key={'path' in target ? target.path : undefined}
        workspaceId={workspaceId}
        target={target}
        titleId={titleId}
        controls={
          <>
            {viewport >= range.min * 2 && (
              <Button
                type="text"
                title="半屏"
                aria-label="半屏"
                icon={<LayoutOutlined />}
                onClick={() => {
                  const half = Math.round(viewport / 2);
                  setPreferred(half);
                  commit(half);
                  setFull(false);
                }}
              />
            )}
            {!compact && (
              <Button
                type="text"
                title={toggleLabel}
                aria-label={toggleLabel}
                icon={
                  full ? <FullscreenExitOutlined /> : <FullscreenOutlined />
                }
                onClick={() => setFull(!full)}
              />
            )}
            <Button
              type="text"
              title="关闭预览"
              aria-label="关闭预览"
              icon={<CloseOutlined />}
              onClick={onClose}
            />
          </>
        }
      />
    </Drawer>
  );
}
