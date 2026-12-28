import {
  CloseOutlined,
  ExpandAltOutlined,
  FileAddOutlined,
  PlusOutlined,
  QuestionCircleOutlined,
} from '@ant-design/icons';
import { Button, Dropdown, message } from 'antd';
import React, { Suspense } from 'react';
import { fileError, readLines } from '../references/fileTreeApi';
import {
  addFileToContext,
  quickPrompts,
  taskPrefill,
  type Confirm,
} from '../references/addToContext';
import type { SideOpenRequest } from '../documents/SideOpener';
import { publishComposerInsert } from '../integration/composerInsert';
import { useStudio } from './StudioContext';
import type { PreviewActionContext } from '../documents/PreviewContent';

const PreviewContent = React.lazy(() =>
  process.env.NODE_ENV === 'test'
    ? Promise.resolve(
        require('../documents/PreviewContent') as typeof import('../documents/PreviewContent'),
      )
    : import('../documents/PreviewContent'),
);

type ResourceTarget = SideOpenRequest & { nonce?: number };

export function ResourceActions({
  context,
  target,
  narrow,
  confirm,
}: {
  context: PreviewActionContext;
  target: ResourceTarget;
  narrow?: boolean;
  confirm?: Confirm;
}) {
  const studio = useStudio()!;
  const { preview, range, page } = context;
  const [busy, setBusy] = React.useState(false);
  const activeScope = React.useRef(studio.referenceScope);
  React.useEffect(() => {
    activeScope.current = studio.referenceScope;
    return () => {
      activeScope.current = '';
    };
  }, [studio.referenceScope]);
  if (!target.ref)
    return (
      <Button size="small" onClick={() => studio.setFilesOpen(true)}>
        从文件列表选取引用
      </Button>
    );
  const partial =
    page && (page.startLine !== 1 || page.endLine !== page.totalLines);
  const anchor =
    range ??
    (page?.startLine === target.ref.anchor?.startLine
      ? target.ref.anchor
      : partial
        ? page.resourceRef.anchor
        : undefined);
  const ref = { ...target.ref, anchor };
  const code = studio.shape === 'code' && preview.kind === 'code';
  const prompts = quickPrompts(code);
  const add = async (question?: string) => {
    if (!page || busy) return;
    setBusy(true);
    try {
      const data = anchor?.startLine
        ? await readLines(
            ref,
            anchor.startLine,
            anchor.endLine ?? anchor.startLine,
          )
        : page;
      if (activeScope.current !== studio.referenceScope) return;
      const result = await addFileToContext(
        {
          workspaceId: studio.workspaceId,
          scope: studio.referenceScope,
          references: studio.references,
          confirm,
        },
        {
          ref: anchor ? data.resourceRef : ref,
          content: data.content,
          language: preview.language,
        },
      );
      if (activeScope.current !== studio.referenceScope) return;
      if (result.status === 'failed') {
        message.error('无法添加这份文件，请刷新文件列表后重新选择');
        return;
      }
      if (result.status === 'cancelled') return;
      if (narrow) studio.closeSide();
      if (studio.tabs.current.page.kind !== 'chat')
        studio.tabs.activate(studio.tabs.chat);
      if (question) {
        publishComposerInsert(question);
        message.info('问题已放入输入框，确认后发送');
      } else
        message.info(
          result.status === 'added'
            ? '已添加到对话草稿，尚未发送'
            : '这条引用已经在草稿里',
        );
    } catch (error) {
      message.error(fileError(error));
    } finally {
      setBusy(false);
    }
  };
  return (
    <>
      {page && (
        <>
          <span aria-live="polite" style={{ fontSize: 12 }}>
            {anchor
              ? `已选第 ${anchor.startLine}–${anchor.endLine} 行`
              : partial
                ? '将引用当前行段'
                : code
                  ? '点击行号选择，按住 Shift 可连选'
                  : '将引用整份文件'}
          </span>
          <Button
            size="small"
            loading={busy}
            icon={<PlusOutlined />}
            onClick={() => void add()}
          >
            添加到对话
          </Button>
          <Dropdown
            trigger={['click']}
            disabled={busy}
            menu={{
              items: prompts.map(({ key, label }) => ({ key, label })),
              onClick: ({ key }) => {
                const prompt = prompts.find((p) => p.key === key);
                if (prompt) void add(prompt.text);
              },
            }}
          >
            <Button size="small" icon={<QuestionCircleOutlined />}>
              快捷提问
            </Button>
          </Dropdown>
        </>
      )}
      {!studio.readOnly && (
        <Button
          size="small"
          icon={<FileAddOutlined />}
          title="预填引用位置，确认后才会创建"
          onClick={() => studio.newTask('task', taskPrefill([ref]))}
        >
          创建任务
        </Button>
      )}
    </>
  );
}

/** 并排副栏与资源标签页共用的预览：文件原文、行选择与共用动作。 */
export function ResourceView({
  target,
  mode,
  narrow,
  fromSearch,
}: {
  target: ResourceTarget;
  mode: 'side' | 'tab';
  fromSearch?: boolean;
  narrow?: boolean;
}) {
  const studio = useStudio()!;
  const lines = !!target.ref && studio.shape === 'code';
  const upgrade = () =>
    studio.openResource({
      path: target.path,
      ref: target.ref,
      canPreview: target.canPreview,
    });
  const controls =
    mode === 'side' ? (
      <>
        <Button
          type="text"
          icon={<ExpandAltOutlined />}
          title="在标签页打开"
          aria-label="在标签页打开"
          onClick={upgrade}
        />
        <CloseSide narrow={narrow} close={studio.closeSide} />
      </>
    ) : undefined;
  return (
    <Suspense fallback={<div style={{ padding: 24 }}>正在加载预览…</div>}>
      <PreviewContent
        key={JSON.stringify(target)}
        workspaceId={studio.workspaceId}
        target={{ path: target.path }}
        resource={target}
        anchorToken={target.nonce}
        controls={controls}
        onTitleDoubleClick={mode === 'side' ? upgrade : undefined}
        selection={
          fromSearch
            ? undefined
            : {
                lines,
                actions: (context) => (
                  <ResourceActions
                    context={context}
                    target={target}
                    narrow={narrow}
                  />
                ),
              }
        }
      />
    </Suspense>
  );
}

function CloseSide({ narrow, close }: { narrow?: boolean; close: () => void }) {
  const label = narrow ? '返回对话' : '关闭副栏';
  return (
    <Button
      type="text"
      icon={<CloseOutlined />}
      title={label}
      aria-label={label}
      onClick={close}
    />
  );
}

export function SidePreview({ narrow }: { narrow: boolean }) {
  const studio = useStudio()!;
  const side = studio.side;
  if (!side) return null;
  const target = 'search' in side ? side.search : side;
  const onQuote = 'search' in side && side.onQuote;
  return (
    <aside
      className="ps-side"
      data-narrow={narrow}
      aria-label="并排预览"
      data-testid="side-preview"
    >
      {'content' in target && (
        <div className="ps-side-actions">
          <CloseSide narrow={narrow} close={studio.closeSide} />
        </div>
      )}
      <div key={side.nonce} className="ps-side-content">
        {'content' in target ? (
          target.content
        ) : (
          <ResourceView
            target={target}
            mode="side"
            narrow={narrow}
            fromSearch={'search' in side}
          />
        )}
      </div>
      {onQuote && !studio.readOnly && (
        <div className="ps-side-actions">
          <Button
            type="primary"
            onClick={() => {
              onQuote();
              studio.closeSide();
              if (studio.tabs.current.page.kind !== 'chat')
                studio.tabs.activate(studio.tabs.chat);
            }}
          >
            添加到对话
          </Button>
        </div>
      )}
    </aside>
  );
}
