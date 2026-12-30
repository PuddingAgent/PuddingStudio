import { DownloadOutlined, QrcodeOutlined, ReloadOutlined } from '@ant-design/icons';
import {
  Alert, Button, Card, Checkbox, Descriptions, Empty, Flex, Pagination, Popconfirm,
  Popover, QRCode, Select, Space, Spin, Tabs, Tag, Timeline, Typography, message,
} from 'antd';
import React, { useEffect, useState } from 'react';
import { ResponsiveModal } from '@/components/ResponsiveOverlay';
import type { WorkspaceRole } from '@/contracts/workspaceRole';
import {
  artifactsApi, feedbackTarget, type Artifact, type ArtifactChannel,
  type ArtifactPlatform, type FeedbackTarget, type Release,
} from '@/services/artifactsApi';
import { PublishRelease, ShareArtifact, UploadArtifact } from './ArtifactActions';
import { apkLink, artifactAccess, channels, fileSize, platforms } from './artifactRules';

interface Props {
  workspaceId: string;
  workspaceRole: WorkspaceRole;
  onReport: (target: FeedbackTarget) => void;
}

const pageSize = 20;

export default function ArtifactCenter(props: Props) {
  return <WorkspaceArtifacts key={props.workspaceId + ':' + props.workspaceRole} {...props} />;
}

function WorkspaceArtifacts({ workspaceId, workspaceRole, onReport }: Props) {
  const access = artifactAccess(workspaceRole);
  const api = artifactsApi(workspaceId);
  const [tab, setTab] = useState('versions');
  const [page, setPage] = useState(1);
  const [platform, setPlatform] = useState<ArtifactPlatform>();
  const [channel, setChannel] = useState<ArtifactChannel>();
  const [version, setVersion] = useState<Release>();
  const [releases, setReleases] = useState<Release[]>([]);
  const [files, setFiles] = useState<Artifact[]>([]);
  const [total, setTotal] = useState(0);
  const [loading, setLoading] = useState(true);
  const [failed, setFailed] = useState(false);
  const [refresh, setRefresh] = useState(0);
  const [selected, setSelected] = useState<Artifact[]>([]);
  const [editor, setEditor] = useState<'upload' | 'publish'>();
  const [sharing, setSharing] = useState<Artifact>();
  const [detail, setDetail] = useState<Artifact>();
  const [downloading, setDownloading] = useState<string>();
  const [scan, setScan] = useState(() => new URLSearchParams(location.search).get('download'));

  const reload = () => setRefresh(value => value + 1);
  function showFiles(release?: Release) {
    setVersion(release);
    setPage(1);
    setChannel(undefined);
    setPlatform(undefined);
    setTab('files');
  }

  useEffect(() => {
    let active = true;
    const source = artifactsApi(workspaceId);
    setLoading(true);
    setFailed(false);
    async function load() {
      if (tab === 'versions') {
        const result = await source.releases();
        if (active) setReleases(result.items);
      } else {
        const result = await source.artifacts({ page, pageSize, platform, channel, releaseId: version?.releaseId });
        if (!active) return;
        setFiles(result.items);
        setTotal(result.total);
      }
    }
    load().catch(() => { if (active) setFailed(true); })
      .finally(() => { if (active) setLoading(false); });
    return () => { active = false; };
  }, [workspaceId, tab, page, platform, channel, version, refresh]);

  async function download(id: string, name: string) {
    if (downloading) {
      message.info('请等待当前文件下载完成。');
      return;
    }
    setDownloading(id);
    try {
      const blob = await api.download(id);
      if (!(blob instanceof Blob) || !blob.size || (name.endsWith('.apk') && blob.type.startsWith('text/html')))
        throw new Error();
      const anchor = document.createElement('a');
      anchor.href = URL.createObjectURL(blob);
      anchor.download = name;
      try {
        anchor.click();
      } finally {
        URL.revokeObjectURL(anchor.href);
      }
      setScan(null);
    } catch {
      message.error('下载未完成，请确认文件仍可用并重新下载。');
    } finally {
      setDownloading(undefined);
    }
  }

  async function reportVersion(release: Release) {
    try {
      const items = release.artifacts ?? (await api.artifacts({ releaseId: release.releaseId })).items;
      const available = items.filter(item => access.visible(item.channel));
      if (available.length > 1) {
        showFiles(release);
        message.info('此版本有多个文件，请在对应的文件旁点击「提 Bug」。');
      } else {
        onReport(feedbackTarget(available[0], release));
      }
    } catch {
      message.error('未能读取这个版本的文件，请重新点击提 Bug。');
    }
  }

  const visibleFiles = files.filter(item => access.visible(item.channel));
  const visibleReleases = releases.filter(item => !item.isPrerelease || access.preview)
    .sort((a, b) => Date.parse(b.publishedAtUtc) - Date.parse(a.publishedAtUtc));
  const upload = access.upload && (
    <Button onClick={() => setEditor('upload')}>上传制成品</Button>
  );
  const retry = <Button icon={<ReloadOutlined />} onClick={reload}>刷新</Button>;

  return (
    <Flex vertical gap="middle" style={{ overflowWrap: 'anywhere' }}>
      <Flex gap="small" align="center" justify="space-between" wrap>
        <h1>{access.upload ? '制成品与发布' : '制成品下载'}</h1>
        <Space wrap>
          {retry}
          {upload}
          {access.upload && <Button type="primary" onClick={() => {
            if (selected.length) setEditor('publish');
            else {
              showFiles();
              message.info('请先勾选要发布的制成品。');
            }
          }}>发布版本{selected.length ? '（' + selected.length + '）' : ''}</Button>}
        </Space>
      </Flex>
      <Tabs activeKey={tab} onChange={setTab} items={[
        { key: 'versions', label: '版本时间线' },
        { key: 'files', label: access.upload ? '构建列表' : '全部文件' },
      ]} />
      {tab === 'files' && (
        <Space wrap>
          {version && <Tag closable onClose={() => showFiles()}>{version.tag}</Tag>}
          <Select aria-label="平台" allowClear placeholder="全部平台" style={{ width: 140 }}
            value={platform} onChange={value => { setPlatform(value); setPage(1); }}
            options={Object.entries(platforms).map(([value, label]) => ({ value, label }))} />
          {access.preview && <Select aria-label="版本类型" allowClear placeholder="全部类型"
            style={{ width: 140 }} value={channel} onChange={value => { setChannel(value); setPage(1); }}
            options={(Object.keys(channels) as ArtifactChannel[]).filter(access.visible)
              .map(value => ({ value, label: channels[value] }))} />}
          {!!selected.length && <Button type="link" onClick={() => setSelected([])}>取消全部勾选</Button>}
        </Space>
      )}
      {loading ? <Spin /> : failed ? (
        <Alert type="error" showIcon message="列表未能加载，请检查网络后刷新。" action={retry} />
      ) : tab === 'versions' ? (
        visibleReleases.length ? <Timeline style={{ paddingTop: 8 }} items={visibleReleases.map(release => ({
          key: release.releaseId,
          color: release.isPrerelease ? 'blue' : 'green',
          children: <Card size="small">
            <Flex align="center" gap="small" wrap>
              <Typography.Text strong>{release.tag}</Typography.Text>
              <Tag color={release.isPrerelease ? 'blue' : 'green'}>
                {release.isPrerelease ? '预发布' : '正式版'}
              </Tag>
              <Typography.Text type="secondary">{new Date(release.publishedAtUtc).toLocaleString()}</Typography.Text>
            </Flex>
            {release.title !== release.tag && <Typography.Title level={5}>{release.title}</Typography.Title>}
            {release.notesMarkdown && <Typography.Paragraph style={{ whiteSpace: 'pre-wrap' }}
              ellipsis={{ rows: 4, expandable: true, symbol: '展开' }}>{release.notesMarkdown}</Typography.Paragraph>}
            <Space wrap>
              <Button onClick={() => showFiles(release)}>查看制成品</Button>
              {access.report && <Button onClick={() => reportVersion(release)}>针对此版本提 Bug</Button>}
            </Space>
          </Card>,
        }))} /> : (
          <Empty description="还没有可查看的版本">
            <Button onClick={() => showFiles()}>查看全部文件</Button>
          </Empty>
        )
      ) : (
        <>
          {!visibleFiles.length && <Empty description="暂时没有可下载的文件">
            {version || platform || channel ? <Button onClick={() => showFiles()}>清除筛选</Button> : upload || retry}
          </Empty>}
          {visibleFiles.map(item => (
            <Card size="small" key={item.artifactId}>
              <Flex justify="space-between" align="center" gap="small" wrap>
                <Flex vertical gap="small">
                  <Space wrap>
                    {access.upload && item.channel !== 'release' && (
                      <Checkbox aria-label={'选择 ' + item.name}
                        checked={selected.some(file => file.artifactId === item.artifactId)}
                        onChange={e => setSelected(e.target.checked
                          ? [...selected, item]
                          : selected.filter(file => file.artifactId !== item.artifactId))} />
                    )}
                    <Typography.Text strong>{item.name}</Typography.Text>
                    <Tag>{channels[item.channel]}</Tag>
                  </Space>
                  <Typography.Text type="secondary">
                    {[platforms[item.platform], item.version, fileSize(item.sizeBytes),
                      new Date(item.createdAtUtc).toLocaleString()].filter(Boolean).join(' · ')}
                  </Typography.Text>
                </Flex>
                <Space wrap>
                  <Button type="primary" icon={<DownloadOutlined />} loading={downloading === item.artifactId}
                    onClick={() => download(item.artifactId, item.name)}>下载</Button>
                  {/\.apk$/i.test(item.name) && <Popover trigger="click" title="成员登录后可下载"
                    content={<QRCode type="svg" value={apkLink(workspaceId, item.artifactId)} />}>
                    <Button icon={<QrcodeOutlined />}>扫码安装</Button>
                  </Popover>}
                  <Button onClick={() => setDetail(item)}>详情</Button>
                  {access.report && <Button onClick={() => onReport(feedbackTarget(item, version))}>提 Bug</Button>}
                  {access.manager && <Button onClick={() => setSharing(item)}>限时外链</Button>}
                </Space>
              </Flex>
            </Card>
          ))}
          {total > pageSize && <Pagination current={page} total={total} pageSize={pageSize}
            showSizeChanger={false} onChange={setPage} />}
        </>
      )}
      {detail && <ResponsiveModal title="制成品详情" open footer={null} onCancel={() => setDetail(undefined)}>
        <Descriptions column={1} size="small">
          <Descriptions.Item label="文件">{detail.name}</Descriptions.Item>
          <Descriptions.Item label="版本">{detail.version || '未填写'}</Descriptions.Item>
          <Descriptions.Item label="大小">{fileSize(detail.sizeBytes)}</Descriptions.Item>
          <Descriptions.Item label="SHA-256">
            <Typography.Text copyable style={{ wordBreak: 'break-all' }}>{detail.sha256}</Typography.Text>
          </Descriptions.Item>
          {detail.commitSha && <Descriptions.Item label="代码提交"><Typography.Text copyable>
            {detail.commitSha}
          </Typography.Text></Descriptions.Item>}
          {detail.taskId && <Descriptions.Item label="关联任务">{detail.taskId}</Descriptions.Item>}
          {detail.expiresAtUtc && <Descriptions.Item label="到期时间">
            {new Date(detail.expiresAtUtc).toLocaleString()}
          </Descriptions.Item>}
        </Descriptions>
        {access.canDelete(detail) && <Popconfirm title="永久删除此制成品？"
          description="所有成员将无法继续下载此文件。" onConfirm={async () => {
            try {
              await api.deleteArtifact(detail.artifactId);
              setSelected(selected.filter(file => file.artifactId !== detail.artifactId));
              setDetail(undefined);
              if (page > 1 && files.length === 1) setPage(page - 1);
              else reload();
            } catch {
              message.error('删除未完成，请刷新列表后重试。');
            }
          }}><Button danger>删除文件</Button></Popconfirm>}
      </ResponsiveModal>}
      {editor === 'upload' && <UploadArtifact workspaceId={workspaceId}
        cancel={() => setEditor(undefined)} complete={() => { setEditor(undefined); showFiles(); reload(); }} />}
      {editor === 'publish' && <PublishRelease workspaceId={workspaceId} files={selected} manager={access.manager}
        cancel={() => setEditor(undefined)} complete={() => {
          setEditor(undefined); setSelected([]); setTab('versions'); reload();
        }} />}
      {sharing && <ShareArtifact workspaceId={workspaceId} artifact={sharing} cancel={() => setSharing(undefined)} />}
      {scan && <ResponsiveModal open title="下载 Android 安装包" okText="下载"
        confirmLoading={downloading === scan} onOk={() => download(scan, 'Pudding.apk')}
        onCancel={() => setScan(null)}>请确认二维码来自可信的项目成员。</ResponsiveModal>}
    </Flex>
  );
}
