import { useState } from 'react';
import { clampWidth } from '../sideArtifact/sidePanelSizing';
import { useNarrow } from './useNarrow';

function useWidthPreference(key: string) {
  const [preferred, setPreferred] = useState(() => {
    try {
      const width = Number(localStorage.getItem(key));
      if (Number.isFinite(width) && width > 0) return width;
    } catch {
      // 隐私模式下仍可在当前页面调整。
    }
    return undefined;
  });
  const save = (width?: number) => {
    try {
      if (width === undefined) localStorage.removeItem(key);
      else localStorage.setItem(key, String(width));
    } catch {
      // 存储被禁用或已满。
    }
  };
  return {
    preferred,
    onWidthChange: setPreferred,
    onCommit: save,
    onReset: () => {
      setPreferred(undefined);
      save();
    },
  };
}

export function useStudioPanels(
  sidebarOpen: boolean | undefined,
  filesOpen: boolean,
  hasPreview: boolean,
  hasToolbar: boolean,
) {
  const { container, narrow, overlay, available, rail } =
    useNarrow(sidebarOpen);
  const { preferred: left, ...sidebar } = useWidthPreference(
    'pudding.chat.studioSidebarWidth',
  );
  const { preferred: right, ...files } = useWidthPreference(
    'pudding.chat.studioFilesWidth',
  );

  // .ps-pane 两侧边框、右侧工具栏和文件抽屉间距均占用横向空间。
  // 并排预览占 42%（最小 360px），给对话和预览各保留至少 360px。
  const docked = filesOpen && !overlay;
  const budget =
    available -
    2 -
    (hasToolbar ? 40 : 0) -
    (docked ? 8 : 0) -
    360 -
    (hasPreview && !narrow ? 360 : 0);
  const leftRange = {
    min: 200,
    max: Math.min(420, budget - (docked ? 280 : 0)),
    initial: rail,
  };
  const leftWidth =
    sidebarOpen && !overlay ? clampWidth(left ?? rail, leftRange) : rail;
  const rightRange = {
    min: 280,
    max: Math.min(720, budget - leftWidth),
    initial: 280,
  };
  const rightWidth = docked
    ? clampWidth(right ?? rightRange.initial, rightRange)
    : 0;
  // 先按保存的宽度排版，再限制左侧手柄，避免拖一侧时另一侧跟着缩小。
  return {
    container,
    narrow,
    overlay,
    sidebar: sidebarOpen &&
      !overlay && {
        ...sidebar,
        width: leftWidth,
        range: { ...leftRange, max: Math.min(420, budget - rightWidth) },
      },
    files: docked && { ...files, width: rightWidth, range: rightRange },
  };
}
