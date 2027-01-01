import {
  RichMarkdown,
  type RichMarkdownProps,
} from '@/components/markdown/RichMarkdown';
import { recordPerfEvent } from '@/utils/perfEventRuntime';
import { getVisionArtifactUrl } from '@/utils/visionArtifact';
import React from 'react';
import { OpenDeliverable } from '../documents/DeliverableProvider';
import {
  markedPath,
  rehypeDeliverableLinks,
} from '../documents/deliverableLinks';
import { ZoomableImage } from './ImagePreviewOverlay';
import { useArtifactData } from './richblocks/ArtifactDataContext';
import { resolveRichBlock } from './richblocks/RichBlockRegistry';

interface MarkdownBlockProps {
  markdownText: string;
  styles: Record<string, string>;
  isStreaming?: boolean;
  workspaceId?: string;
  taskImages?: boolean;
}

const recordRender: RichMarkdownProps['onRendered'] = (metrics) => {
  recordPerfEvent('chat.markdown.render', metrics, { throttleMs: 500 });
};

// MessageItem 按需加载此模块。交付物、图表数据和面板交互只由聊天宿主注入。
const MarkdownBlock = React.memo(
  function MarkdownBlock({
    markdownText,
    styles,
    isStreaming,
    workspaceId,
    taskImages,
  }: MarkdownBlockProps) {
    const artifactData = useArtifactData();
    const open = React.useContext(OpenDeliverable);
    const link = React.useMemo<RichMarkdownProps['link']>(
      () =>
        ({ children, node: _node, title: _title, ...props }) => {
          const path = markedPath(props.href);
          if (!open || !path) return <a {...props}>{children}</a>;
          return (
            <button
              type="button"
              className={styles.deliverableLink}
              title={path}
              aria-haspopup="dialog"
              onClick={() => open({ path })}
            >
              {children}
            </button>
          );
        },
      [styles, open],
    );
    const extraRichBlocks = React.useCallback(
      (language: string, code: string) => {
        if (language === 'image' && workspaceId) {
          const id = resolveVisionArtifactId(code);
          if (id) {
            return (
              <ZoomableImage
                src={getVisionArtifactUrl(workspaceId, id)}
                alt="智能体生成的图片"
                wrapperClassName={styles.artifactImageWrap}
                imgClassName={styles.artifactImage}
                loading="lazy"
              />
            );
          }
        }
        const Block = resolveRichBlock(language);
        return (
          Block && (
            <Block
              code={code}
              resolveArtifactRows={artifactData?.resolveArtifactRows}
            />
          )
        );
      },
      [workspaceId, styles, artifactData],
    );
    return (
      <RichMarkdown
        content={markdownText}
        styles={styles}
        workspaceId={workspaceId}
        isStreaming={isStreaming}
        allowHtml
        allowPublicImages={!taskImages}
        hasPictureGroup={taskImages}
        extraRichBlocks={extraRichBlocks}
        link={link}
        beforeSanitize={open ? [rehypeDeliverableLinks] : undefined}
        onPreviewCode={open ?? undefined}
        onRendered={recordRender}
      />
    );
  },
  (previous, next) =>
    previous.markdownText === next.markdownText &&
    previous.isStreaming === next.isStreaming &&
    previous.workspaceId === next.workspaceId &&
    previous.taskImages === next.taskImages,
);

const VISION_ARTIFACT_ID = /^vision-[a-f0-9]{32}$/i;
const VISION_ARTIFACT_FILE =
  /(?:^|[\\/])(vision-[a-f0-9]{32})\.(?:jpe?g|png|webp|gif|bmp)$/i;

function resolveVisionArtifactId(reference: string): string | undefined {
  const value = reference.trim();
  if (!value || value.includes('\n') || /^https?:\/\//i.test(value)) {
    return undefined;
  }
  if (VISION_ARTIFACT_ID.test(value)) return value.toLowerCase();
  return VISION_ARTIFACT_FILE.exec(value)?.[1].toLowerCase();
}

export default MarkdownBlock;
