import type { ComponentType } from 'react';

/** renderer 契约：展示组件（入参 = presentation.meta + 原始 payload 片段，均可选）。 */
export type PresentationRenderer = ComponentType<{
  meta?: Record<string, unknown> | null;
  payload?: unknown;
}>;
