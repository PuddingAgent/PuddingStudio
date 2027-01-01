import { ResponsiveModal } from '@/components/ResponsiveOverlay';
import { useThemeMode } from '@/components/ThemeMode';
import {
  CodeOutlined,
  CopyOutlined,
  FullscreenOutlined,
  PictureOutlined,
  ZoomInOutlined,
  ZoomOutOutlined,
} from '@ant-design/icons';
import { Button, theme } from 'antd';
import React, { useEffect, useLayoutEffect, useRef, useState } from 'react';
import './MermaidBlock.less';

/**
 * Mermaid 围栏渲染器（` ```mermaid `）。
 *
 * ## 三条硬约束（来自 2026-10-19 调研报告）
 *
 * 1. **必须懒加载**：mermaid 主入口 173.5 KB gzip，绝不能进 chat 首屏。
 *    这里用 `await import('mermaid')`，由 `React.lazy` 在上层兜住。
 * 2. **必须串行**：`mermaid.render` 会操作内部全局状态与一个隐藏的临时容器，
 *    并发渲染会互相踩（图表串味、id 冲突）。用模块级 Promise 链排队。
 * 3. **必须再消毒**：即便 `securityLevel: 'strict'` 已让 mermaid 内部走 DOMPurify，
 *    我们仍把返回的 SVG 再洗一遍后再插入 DOM——它是字符串，插入就是
 *    `dangerouslySetInnerHTML` 级别的 sink，不能只信任上游一次。
 *
 * ## 失败必须降级
 *
 * 语法错误、版本不兼容、库加载失败都不能留白：回退成代码块 + 一行原因，
 * 用户至少还能复制原文去别处渲染。
 */

/** 全站唯一的渲染队列：同一时刻只允许一个 mermaid.render 在跑。 */
let renderQueue: Promise<unknown> = Promise.resolve();
let renderSeq = 0;

/** 动态加载得到的最小接口面（只写我们真用到的方法，避免绑定具体实现）。 */
export interface MermaidLib {
  initialize: (config: Record<string, unknown>) => void;
  render: (id: string, code: string) => Promise<{ svg: string }>;
}

export interface PurifyLib {
  sanitize: (html: string, options?: Record<string, unknown>) => string;
}

/**
 * 动态加载器。默认走真 `import()`，测试可替换。
 *
 * 为什么要把这一步抽出来：jest 的 CommonJS 运行时无法执行 `import()`
 * （会报 ERR_VM_DYNAMIC_IMPORT_CALLBACK_MISSING_FLAG），若不注入，
 * 成功路径根本无法测——只能测到降级分支。
 */
let loadLibs = async (): Promise<[MermaidLib, PurifyLib]> => {
  const [{ default: mermaid }, { default: DOMPurify }] = await Promise.all([
    import('mermaid'),
    import('dompurify'),
  ]);
  return [mermaid as unknown as MermaidLib, DOMPurify as unknown as PurifyLib];
};

/** 仅测试使用：替换动态加载器。返回还原函数。 */
export function __setRichBlockLoadersForTest(
  loader: () => Promise<[MermaidLib, PurifyLib]>,
): () => void {
  const previous = loadLibs;
  loadLibs = loader;
  return () => {
    loadLibs = previous;
  };
}

const enqueue = <T,>(task: () => Promise<T>): Promise<T> => {
  const run = renderQueue.then(task, task);
  // 队列自身永不 reject，否则后续任务会被前一个失败阻断。
  renderQueue = run.then(
    () => undefined,
    () => undefined,
  );
  return run;
};

const mermaidConfig = {
  startOnLoad: false,
  securityLevel: 'strict',
  suppressErrorRendering: true,
  // SVG 白名单会移除 foreignObject，让 Mermaid 直接生成可保留的文字标签。
  htmlLabels: false,
  // 图表里的超长文本会拖垮布局；与官方默认 50000 保持一致，显式写出便于审计。
  maxTextSize: 50000,
} as const;

type Status = 'rendering' | 'ready' | 'failed';

export interface MermaidBlockProps {
  code: string;
  /** 用于测试与排障：渲染成功/失败都会带上。 */
  testId?: string;
}

export const MermaidBlock: React.FC<MermaidBlockProps> = ({
  code,
  testId = 'mermaid-block',
}) => {
  const [status, setStatus] = useState<Status>('rendering');
  const [svg, setSvg] = useState('');
  const [reason, setReason] = useState('');

  const { isDark } = useThemeMode();
  const { token } = theme.useToken();
  const [source, setSource] = useState(false);
  const [zoom, setZoom] = useState(100);
  const [attempt, setAttempt] = useState(0);
  const [copyHint, setCopyHint] = useState('');
  const diagram = useRef<HTMLDivElement>(null);
  const inline = useRef<HTMLDivElement>(null);
  const expandButton = useRef<HTMLButtonElement | HTMLAnchorElement>(null);
  // 打开全屏时保留原处高度，避免长消息滚动跳位。两处只挂载一个 SVG，内部 id 不重复。
  const [reservedHeight, setReservedHeight] = useState<number>();
  const expanded = reservedHeight !== undefined;

  useEffect(() => {
    if (!copyHint) return;
    const timer = setTimeout(() => setCopyHint(''), 2400);
    return () => clearTimeout(timer);
  }, [copyHint]);

  async function copySource() {
    try {
      await navigator.clipboard.writeText(code);
      setCopyHint('源码已复制');
    } catch {
      setSource(true);
      setCopyHint('无法访问剪贴板，请选中下方源码复制');
    }
  }

  useEffect(() => {
    let cancelled = false;
    setStatus('rendering');
    setSvg('');
    setReason('');

    enqueue(async () => {
      if (cancelled) return '';
      const [mermaid, DOMPurify] = await loadLibs();
      mermaid.initialize({
        ...mermaidConfig,
        theme: isDark ? 'dark' : 'default',
      });
      const id = `pb-mermaid-${++renderSeq}`;
      const result = await mermaid.render(id, code);
      return DOMPurify.sanitize(result.svg, {
        USE_PROFILES: { svg: true, svgFilters: true },
      });
    })
      .then((clean) => {
        if (cancelled) return;
        setSvg(clean);
        setStatus('ready');
      })
      .catch((error: unknown) => {
        if (cancelled) return;
        const message =
          error instanceof Error
            ? error.message
            : String(error ?? 'unknown error');
        setReason(message);
        setStatus('failed');
      });

    return () => {
      cancelled = true;
    };
  }, [code, isDark, attempt]);

  const failed = status === 'failed';
  const showCode = source || failed;
  // Mermaid 先在临时容器中测量，插回真实布局后字体和节点边界可能变化。
  // 只在实际图元溢出时修正 viewBox，保留图表原有的留白与比例。
  useLayoutEffect(() => {
    const element = diagram.current?.querySelector('svg');
    if (!element?.getBBox) return;
    const bounds = element.getBBox();
    const box = element.viewBox.baseVal;
    if (
      !bounds.width ||
      !bounds.height ||
      (bounds.x >= box.x &&
        bounds.y >= box.y &&
        bounds.x + bounds.width <= box.x + box.width &&
        bounds.y + bounds.height <= box.y + box.height)
    )
      return;
    const padded = [
      bounds.x - 8,
      bounds.y - 8,
      bounds.width + 16,
      bounds.height + 16,
    ];
    element.setAttribute('viewBox', padded.join(' '));
    if (!expanded) element.style.maxWidth = padded[2] + 'px';
  }, [svg, expanded, showCode, status]);

  const controls = (
    <div
      role="group"
      aria-label="图表操作"
      className="pudding-mermaid-controls"
      style={{
        background: token.colorBgElevated,
        boxShadow: token.boxShadowTertiary,
      }}
    >
      {copyHint && <span role="status">{copyHint}</span>}
      {expanded && !showCode && (
        <>
          <Button
            type="text"
            size="small"
            title="缩小"
            aria-label="缩小"
            icon={<ZoomOutOutlined />}
            disabled={zoom <= 50}
            onClick={() => setZoom(zoom - 25)}
          />
          <Button
            type="text"
            size="small"
            title="恢复原始大小"
            aria-label="恢复原始大小"
            onClick={() => setZoom(100)}
          >
            {zoom}%
          </Button>
          <Button
            type="text"
            size="small"
            title="放大"
            aria-label="放大"
            icon={<ZoomInOutlined />}
            disabled={zoom >= 400}
            onClick={() => setZoom(zoom + 25)}
          />
        </>
      )}
      {!failed && (
        <Button
          type="text"
          size="small"
          title={source ? '查看图表' : '查看源码'}
          aria-label={source ? '查看图表' : '查看源码'}
          icon={source ? <PictureOutlined /> : <CodeOutlined />}
          onClick={() => setSource(!source)}
        />
      )}
      <Button
        type="text"
        size="small"
        title="复制源码"
        aria-label="复制源码"
        icon={<CopyOutlined />}
        onClick={copySource}
      />
      {!expanded && (
        <Button
          ref={expandButton}
          type="text"
          size="small"
          title="全屏查看"
          aria-label="全屏查看"
          icon={<FullscreenOutlined />}
          onClick={() => {
            setZoom(100);
            setReservedHeight(inline.current?.offsetHeight ?? 0);
          }}
        />
      )}
    </div>
  );

  const view = (
    <div className="pudding-mermaid-viewport">
      {showCode ? (
        <div
          role={failed ? 'note' : undefined}
          data-testid={failed ? `${testId}-fallback` : `${testId}-source`}
        >
          {failed && (
            <>
              图表未能显示，请检查源码或
              <Button
                type="link"
                size="small"
                onClick={() => setAttempt(attempt + 1)}
              >
                重新绘制
              </Button>
              {reason && (
                <details>
                  <summary>查看绘图错误</summary>
                  {reason}
                </details>
              )}
            </>
          )}
          <pre>
            <code>{code}</code>
          </pre>
        </div>
      ) : status === 'rendering' ? (
        <div
          data-testid={`${testId}-pending`}
          style={{ color: token.colorTextSecondary }}
        >
          正在渲染图表…
        </div>
      ) : (
        <div
          ref={diagram}
          className="pudding-mermaid-svg"
          data-testid={testId}
          style={
            expanded ? { width: `${zoom}%`, height: `${zoom}%` } : undefined
          }
          // SVG 已经由严格模式渲染并通过 DOMPurify 的 SVG 白名单。
          dangerouslySetInnerHTML={{ __html: svg }}
        />
      )}
    </div>
  );

  return (
    <div
      ref={inline}
      className="pudding-mermaid"
      style={{ height: reservedHeight }}
    >
      {!expanded && controls}
      {!expanded && view}
      <ResponsiveModal
        open={expanded}
        title="Mermaid 图表"
        footer={null}
        width="100vw"
        className="pudding-mermaid-fullscreen"
        onCancel={() => setReservedHeight(undefined)}
        afterClose={() => expandButton.current?.focus({ preventScroll: true })}
        destroyOnHidden
      >
        {expanded && controls}
        {expanded && view}
      </ResponsiveModal>
    </div>
  );
};

export default MermaidBlock;
