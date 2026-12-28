import {
  FileOutlined,
  FolderOutlined,
  LinkOutlined,
  PaperClipOutlined,
} from '@ant-design/icons';
import {
  Alert,
  Button,
  Checkbox,
  Flex,
  Segmented,
  Spin,
  Tag,
  Typography,
  theme,
} from 'antd';
import React, {
  useCallback,
  useContext,
  useEffect,
  useRef,
  useState,
} from 'react';
import { OpenDeliverable } from '@/pages/chat/documents/DeliverableProvider';
import { formatBytes } from '@/pages/chat/documents/documentSource';
import { useDeliverableDownload } from '@/pages/chat/documents/downloadFile';
import { supportsExtendedPreview } from '@/pages/chat/documents/previewFile';
import {
  sanitizeFilename,
  triggerDownload,
} from '@/pages/chat/markdown/download';
import { listDirectory } from '@/pages/chat/references/fileTreeApi';
import {
  ArchiveError,
  type DeliverableItem,
  type DeliverableManifest,
  type DeliveryScope,
  downloadArchive,
  loadManifest,
} from './taskDeliverablesApi';

type Folder = { path: string; rootId: string };
type PanelProps = {
  workspaceId: string;
  taskId: string;
  api: { file(post: { commentId: string }): Promise<Blob> };
  renderConclusion: (content: string) => React.ReactNode;
  onOpenDirectory?: (folder: Folder) => void;
};

function useRead<T>(read: (signal: AbortSignal) => Promise<T>) {
  const [data, setData] = useState<T>();
  const [failed, setFailed] = useState(false);
  const [attempt, refresh] = React.useReducer((n) => n + 1, 0);
  useEffect(() => {
    const controller = new AbortController();
    const { signal } = controller;
    setData(undefined);
    setFailed(false);
    read(signal).then(
      (result) => {
        if (!signal.aborted) setData(result);
      },
      () => {
        if (!signal.aborted) setFailed(true);
      },
    );
    return () => controller.abort();
  }, [read, attempt]);
  return { data, failed, refresh };
}

function WorkspaceActions({
  workspaceId,
  path,
  rootId,
  name,
  previewable,
  downloadable,
}: {
  workspaceId: string;
  path: string;
  rootId?: string;
  name: string;
  previewable: boolean;
  downloadable: boolean;
}) {
  const open = useContext(OpenDeliverable);
  const { downloading, download } = useDeliverableDownload(
    workspaceId,
    path,
    name,
    rootId,
  );
  return (
    <>
      {open &&
        (previewable || (downloadable && supportsExtendedPreview(path))) && (
          <Button size="small" onClick={() => open({ path, rootId })}>
            预览
          </Button>
        )}
      {downloadable && (
        <Button size="small" loading={downloading} onClick={download}>
          下载
        </Button>
      )}
    </>
  );
}

function AttachmentActions({
  api,
  item,
  commentId,
}: Pick<PanelProps, 'api'> & {
  item: DeliverableItem;
  commentId: string;
}) {
  const [busy, setBusy] = useState(false);
  const [failed, setFailed] = useState(false);
  const [image, setImage] = useState<Blob>();
  const [url, setUrl] = useState('');
  useEffect(() => {
    if (!image) {
      setUrl('');
      return;
    }
    const src = URL.createObjectURL(image);
    setUrl(src);
    return () => URL.revokeObjectURL(src);
  }, [image]);
  const load = async (preview: boolean) => {
    if (preview && image) {
      setImage(undefined);
      return;
    }
    setBusy(true);
    setFailed(false);
    try {
      const blob = image ?? (await api.file({ commentId }));
      if (!(blob instanceof Blob) || blob.size !== item.sizeBytes)
        throw new Error();
      if (preview) setImage(blob);
      else triggerDownload({ blob, filename: sanitizeFilename(item.label) });
    } catch {
      setFailed(true);
    } finally {
      setBusy(false);
    }
  };
  return (
    <>
      {item.previewable && (
        <Button size="small" disabled={busy} onClick={() => load(true)}>
          {image ? '收起图片' : '预览'}
        </Button>
      )}
      {item.downloadable && (
        <Button size="small" disabled={busy} onClick={() => load(false)}>
          下载
        </Button>
      )}
      {busy && <Spin size="small" />}
      {failed && (
        <span role="alert">附件暂时无法打开，请重新选择预览或下载。</span>
      )}
      {image && url && (
        <img
          src={url}
          alt={item.label}
          style={{ maxWidth: '100%', maxHeight: 320 }}
          onError={() => {
            setImage(undefined);
            setFailed(true);
          }}
        />
      )}
    </>
  );
}

type DirectoryProps = Pick<PanelProps, 'workspaceId' | 'onOpenDirectory'> & {
  path: string;
  rootId?: string;
};

function Directory({
  workspaceId,
  path,
  rootId,
  onOpenDirectory,
}: DirectoryProps) {
  const [expanded, setExpanded] = useState(false);
  return (
    <>
      <Button
        size="small"
        aria-expanded={expanded}
        onClick={() => setExpanded(!expanded)}
      >
        {expanded ? '收起' : '展开'}
      </Button>
      {expanded && (
        <DirectoryPage
          workspaceId={workspaceId}
          path={path}
          rootId={rootId}
          onOpenDirectory={onOpenDirectory}
        />
      )}
    </>
  );
}

function DirectoryPage({
  workspaceId,
  path,
  rootId,
  onOpenDirectory,
}: DirectoryProps) {
  const [offset, setOffset] = useState(0);
  const boundRoot = useRef(rootId);
  const { data, failed, refresh } = useRead(
    useCallback(
      (signal: AbortSignal) =>
        listDirectory(workspaceId, path, {
          rootId: boundRoot.current,
          offset,
          signal,
        }),
      [workspaceId, path, offset],
    ),
  );
  return (
    <div style={{ width: '100%', paddingInlineStart: 16 }}>
      {failed ? (
        <Alert
          type="warning"
          message="暂时无法读取目录，请检查目录是否可访问。"
          action={
            <Button size="small" onClick={refresh}>
              重试
            </Button>
          }
        />
      ) : !data ? (
        <Spin aria-label="正在读取目录" />
      ) : (
        <>
          {onOpenDirectory && (
            <Button
              type="link"
              size="small"
              onClick={() => onOpenDirectory({ path, rootId: data.rootId })}
            >
              在文件抽屉中打开
            </Button>
          )}
          {data.items.map((entry) => (
            <Flex
              key={entry.path}
              align="center"
              gap={6}
              wrap
              style={{ paddingBlock: 4 }}
            >
              {entry.isDirectory ? <FolderOutlined /> : <FileOutlined />}
              <span>{entry.name}</span>
              {entry.size != null && (
                <Typography.Text type="secondary">
                  {formatBytes(entry.size)}
                </Typography.Text>
              )}
              {entry.isDirectory ? (
                <Directory
                  workspaceId={workspaceId}
                  path={entry.path}
                  rootId={data.rootId}
                  onOpenDirectory={onOpenDirectory}
                />
              ) : (
                <WorkspaceActions
                  workspaceId={workspaceId}
                  path={entry.path}
                  rootId={data.rootId}
                  name={entry.name}
                  previewable={entry.canPreview}
                  downloadable
                />
              )}
            </Flex>
          ))}
          {!data.items.length && (
            <>
              目录中没有可见文件。
              <Button type="link" onClick={refresh}>
                刷新目录
              </Button>
            </>
          )}
          {!!offset && (
            <Button size="small" onClick={() => setOffset(0)}>
              回到首页
            </Button>
          )}
          {data.nextOffset != null && (
            <Button
              size="small"
              onClick={() => {
                boundRoot.current = data.rootId;
                if (data.nextOffset != null) setOffset(data.nextOffset);
              }}
            >
              下一页
            </Button>
          )}
        </>
      )}
    </div>
  );
}

const sources = {
  deliverable_comment: '正式交付',
  discussion_comment: '讨论',
  verification_evidence: '验证证据',
  attachment: '附件',
};

function available(item: DeliverableItem) {
  return item.exists && item.status === 'available';
}

function externalLink(item: DeliverableItem) {
  try {
    const url = new URL(item.url ?? '');
    if (
      available(item) &&
      /^https?:$/.test(url.protocol) &&
      !url.username &&
      !url.password
    )
      return (
        <a
          key={item.id}
          href={url.href}
          target="_blank"
          rel="noopener noreferrer"
        >
          <LinkOutlined /> {url.href}
        </a>
      );
  } catch {
    // 无法解析的外链只显示标签。
  }
  return (
    <Typography.Text key={item.id} type="secondary">
      {item.label} · 链接不可用
    </Typography.Text>
  );
}

function Conclusion({
  item,
  renderConclusion,
}: Pick<PanelProps, 'renderConclusion'> & { item: DeliverableItem }) {
  const [expanded, setExpanded] = useState(false);
  const content = item.content;
  const date = new Date(item.createdAtUtc).toLocaleString('zh-CN');
  return (
    <details onToggle={(event) => setExpanded(event.currentTarget.open)}>
      <summary style={{ cursor: 'pointer' }}>
        <strong>交付结论</strong> · {date}
        {!expanded && content && (
          <div
            style={{
              overflow: 'hidden',
              textOverflow: 'ellipsis',
              whiteSpace: 'nowrap',
            }}
          >
            {content}
          </div>
        )}
      </summary>
      {expanded &&
        (content ? renderConclusion(content) : '这次交付只包含附件。')}
    </details>
  );
}

function archiveHint(cause: unknown) {
  if (cause instanceof ArchiveError) {
    if (cause.status === 413)
      return '打包最多支持 500 个文件、8 层目录和 200 MiB。请减少勾选项，分批下载。';
    if (cause.status === 429) return '正在打包其他交付物，请稍后重试。';
    if (cause.status === 404)
      return '没有可打包的文件，交付物可能已变化。请刷新清单后重新选择。';
  }
  return '打包下载失败，请检查网络后重试。';
}

function ManifestItems({
  manifest,
  api,
  renderConclusion,
  onOpenDirectory,
  refresh,
}: Pick<PanelProps, 'api' | 'renderConclusion' | 'onOpenDirectory'> & {
  manifest: DeliverableManifest;
  refresh: () => void;
}) {
  const { workspaceId, items } = manifest;
  const { token } = theme.useToken();
  const [selected, setSelected] = useState<string[]>([]);
  const [packing, setPacking] = useState(false);
  const [hint, setHint] = useState('');
  const pending = useRef<AbortController | null>(null);
  useEffect(() => () => pending.current?.abort(), []);
  const files = items.filter(
    (i) => i.kind === 'file' || i.kind === 'directory',
  );
  const links = items.filter((i) => i.kind === 'external');
  const conclusions = items.filter((i) => i.kind === 'text');
  const directories = files.filter((i) => i.kind === 'directory').length;
  const attachments = files.filter((i) => i.source === 'attachment').length;
  const summaries = conclusions.filter((i) => i.content && available(i));
  const targets = files.filter((i) => available(i) && i.downloadable);
  const pack = async (ids: string[]) => {
    if (pending.current) return;
    const controller = new AbortController();
    pending.current = controller;
    setPacking(true);
    setHint('');
    try {
      const all = ids.length === 0;
      await downloadArchive(
        manifest,
        all ? [...targets, ...summaries].map((i) => i.id) : ids,
        all && summaries.length > 0,
        controller.signal,
      );
    } catch (cause) {
      if (!controller.signal.aborted) setHint(archiveHint(cause));
    } finally {
      pending.current = null;
      setPacking(false);
    }
  };
  return (
    <>
      <Flex gap={4} wrap align="center">
        <Tag>文件 {files.length - directories - attachments}</Tag>
        <Tag>目录 {directories}</Tag>
        <Tag>附件 {attachments}</Tag>
        <Tag>结论 {conclusions.length}</Tag>
        {!!links.length && <Tag>外链 {links.length}</Tag>}
      </Flex>
      {(!!targets.length || !!summaries.length) && (
        <Flex gap={8} wrap align="center">
          <Button
            type="primary"
            size="small"
            loading={packing}
            onClick={() => pack(selected)}
          >
            打包下载 (.zip)
          </Button>
          {selected.length ? (
            <>
              <span>已选 {selected.length} 项</span>
              <Button
                type="link"
                size="small"
                disabled={packing}
                onClick={() => setSelected([])}
              >
                清空选择
              </Button>
            </>
          ) : (
            <Typography.Text type="secondary">
              未勾选时打包全部可用文件、目录和交付结论
            </Typography.Text>
          )}
        </Flex>
      )}
      {hint && (
        <Alert
          type="warning"
          message={hint}
          action={
            <Button size="small" onClick={refresh}>
              刷新清单
            </Button>
          }
        />
      )}
      {manifest.truncated && (
        <Alert
          type="info"
          message="本次只列出部分交付物，打包范围限于清单内的内容。"
          action={
            <Button size="small" onClick={refresh}>
              重新读取
            </Button>
          }
        />
      )}
      {conclusions.map((item) => (
        <Conclusion
          key={item.id}
          item={item}
          renderConclusion={renderConclusion}
        />
      ))}
      {files.map((item) => {
        const active = available(item);
        const directory = item.kind === 'directory';
        const target = item.downloadTarget;
        const attachment = item.source === 'attachment';
        return (
          <Flex
            key={item.id}
            align="center"
            gap={8}
            wrap
            style={{
              borderTop: `1px solid ${token.colorSplit}`,
              paddingTop: 10,
              color: active ? token.colorText : token.colorTextSecondary,
            }}
          >
            <Checkbox
              aria-label={`选择 ${item.label}`}
              disabled={!active || !item.downloadable || packing}
              checked={selected.includes(item.id)}
              onChange={(e) =>
                setSelected(
                  e.target.checked
                    ? [...selected, item.id]
                    : selected.filter((id) => id !== item.id),
                )
              }
            />
            {directory ? (
              <FolderOutlined />
            ) : attachment ? (
              <PaperClipOutlined />
            ) : (
              <FileOutlined />
            )}
            <div style={{ flex: '1 1 128px', minWidth: 0 }}>
              <strong>{item.label}</strong>
              <Flex align="center" gap={4} wrap>
                <Tag>{sources[item.source]}</Tag>
                {item.sizeBytes != null && (
                  <small>{formatBytes(item.sizeBytes)}</small>
                )}
                {directory && item.childCount != null && (
                  <small>
                    {item.childCount}
                    {item.childCountTruncated ? '+' : ''} 项
                  </small>
                )}
                {!active ? (
                  <Tag>{item.status === 'missing' ? '已缺失' : '不可访问'}</Tag>
                ) : !item.downloadable ? (
                  <Tag>不可下载</Tag>
                ) : !target ? (
                  <Tag>仅可打包</Tag>
                ) : (
                  !directory && !item.previewable && <Tag>仅下载</Tag>
                )}
              </Flex>
              {active && item.path && (
                <Typography.Text
                  type="secondary"
                  copyable={{
                    text: item.path,
                    tooltips: ['复制路径', '已复制'],
                  }}
                >
                  {item.path === item.label ? '复制路径' : item.path}
                </Typography.Text>
              )}
            </div>
            {active && target?.type === 'workspace_file' && (
              <WorkspaceActions
                workspaceId={workspaceId}
                path={target.path}
                name={item.label}
                previewable={item.previewable}
                downloadable={item.downloadable}
              />
            )}
            {active && target?.type === 'task_attachment' && (
              <AttachmentActions
                api={api}
                item={item}
                commentId={target.commentId}
              />
            )}
            {active && (directory || !target) && item.downloadable && (
              <Button
                size="small"
                disabled={packing}
                onClick={() => pack([item.id])}
              >
                单独打包
              </Button>
            )}
            {active && target?.type === 'directory_zip' && (
              <Directory
                workspaceId={workspaceId}
                path={target.path}
                onOpenDirectory={onOpenDirectory}
              />
            )}
          </Flex>
        );
      })}
      {!!links.length && <strong>外部链接</strong>}
      {links.map(externalLink)}
    </>
  );
}

function ManifestPanel(props: PanelProps) {
  const { workspaceId, taskId } = props;
  const [scope, setScope] = useState<DeliveryScope>('latest');
  const { data, failed, refresh } = useRead(
    useCallback(
      (signal: AbortSignal) => loadManifest(workspaceId, taskId, scope, signal),
      [workspaceId, taskId, scope],
    ),
  );
  return (
    <section
      aria-label="交付物清单"
      style={{ minWidth: 0, overflowWrap: 'anywhere', marginBlock: 12 }}
    >
      <Flex vertical gap={10}>
        <Flex align="center" wrap gap={8}>
          <strong>交付物清单</strong>
          <Segmented<DeliveryScope>
            size="small"
            value={scope}
            onChange={setScope}
            options={[
              { value: 'latest', label: '最新交付' },
              { value: 'all', label: '全部历史' },
            ]}
          />
          <Button size="small" onClick={refresh}>
            刷新
          </Button>
        </Flex>
        {failed ? (
          <Alert
            type="warning"
            message="暂时无法读取交付物，请检查网络和任务访问权限。"
            action={
              <Button size="small" onClick={refresh}>
                重试
              </Button>
            }
          />
        ) : !data || data.scope !== scope ? (
          <Spin aria-label="正在读取交付物" />
        ) : !data.items.length ? (
          <Flex align="center" wrap>
            {scope === 'latest'
              ? '最近一次交付暂无材料。'
              : '这项任务还没有交付记录。'}
            {scope === 'latest' ? (
              <Button type="link" onClick={() => setScope('all')}>
                查看全部历史
              </Button>
            ) : (
              <Button type="link" onClick={refresh}>
                重新检查
              </Button>
            )}
          </Flex>
        ) : (
          <ManifestItems {...props} manifest={data} refresh={refresh} />
        )}
      </Flex>
    </section>
  );
}

export function TaskDeliverableManifestPanel(props: PanelProps) {
  return (
    <ManifestPanel
      key={JSON.stringify([props.workspaceId, props.taskId])}
      {...props}
    />
  );
}
