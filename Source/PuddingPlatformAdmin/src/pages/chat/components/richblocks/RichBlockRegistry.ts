import { LazyMermaidBlock } from '@/components/markdown/RichBlockBoundary';
import { lazy, type ComponentType, type LazyExoticComponent } from 'react';
import type { RichBlockProps } from './RichBlockProps';
export type { RichBlockProps } from './RichBlockProps';

/**
 * 富媒体围栏注册表：` ```<language> ` → 懒加载渲染器。
 *
 * ## 为什么要有这层间接
 *
 * 体积是硬约束：chat 路由 chunk 门禁 ≤ 496 KiB，而单个可视化库就是百 KB 级
 * （mermaid 主入口 173.5 KB gzip、ECharts 全量 368 KB gzip）。所以**识别**与**加载**
 * 必须分开：识别是同步查表（几字节），加载是 `React.lazy` + 动态 import（首屏零成本）。
 *
 * ## 为什么用声明式围栏而不是任意 HTML
 *
 * 模型只产出**数据**（DSL / JSON），渲染器由我们控制。这样 XSS 面停留在
 * RichMarkdown 已有的那份白名单上，不会因为新增组件而扩大。
 *
 * 新增一类组件 = 在这里加一行；不需要动 Markdown 管线，也不需要新协议。
 */
export type RichBlockComponent = LazyExoticComponent<ComponentType<RichBlockProps>>;

const RICH_BLOCKS: Record<string, RichBlockComponent> = {
  mermaid: LazyMermaidBlock,
  chart: lazy(() => import('./ChartBlock')),
  // 交互面板：survey / variants / draft 的 spec JSON。
  // 渲染器自己从 UiSubmissionContext 取回传通道，因此不需要经 props 透传。
  panel: lazy(() => import('./PanelBlock')),
  // 语音围栏：模型显式“说话”，网页侧用浏览器语音合成播放。
  voice: lazy(() => import('./VoiceBlock')),
};

/** 已注册的围栏语言（用于文档、测试与排障）。 */
export const RICH_BLOCK_LANGUAGES = Object.keys(RICH_BLOCKS);

/**
 * 按围栏语言解析渲染器；未注册返回 undefined（调用方应回退为普通代码块）。
 * 大小写不敏感：模型常写 `Mermaid` / `MERMAID`。
 */
export function resolveRichBlock(language?: string | null): RichBlockComponent | undefined {
  if (!language) return undefined;
  const name = language.trim().toLowerCase();
  return Object.hasOwn(RICH_BLOCKS, name) ? RICH_BLOCKS[name] : undefined;
}

export function isRichBlockLanguage(language?: string | null): boolean {
  return resolveRichBlock(language) !== undefined;
}
