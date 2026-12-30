import { CloudUploadOutlined } from '@ant-design/icons';
import {
  Alert, Button, Form, Input, InputNumber, QRCode, Radio, Select, Space, Typography, Upload, message,
  type UploadFile,
} from 'antd';
import React, { useState } from 'react';
import { ResponsiveModal } from '@/components/ResponsiveOverlay';
import {
  artifactsApi, type Artifact, type ArtifactUpload, type ReleaseDraft, type ShareLink,
} from '@/services/artifactsApi';
import { channels, platforms, publicLink } from './artifactRules';

type DialogProps = {
  workspaceId: string;
  cancel: () => void;
  complete: () => void;
};

const required = [{ required: true, whitespace: true, message: '请填写此项' }];
const options = (source: Record<string, string>) =>
  Object.entries(source).map(([value, label]) => ({ value, label }));

export function UploadArtifact({ workspaceId, cancel, complete }: DialogProps) {
  const [form] = Form.useForm<Omit<ArtifactUpload, 'file'> & { files: UploadFile[] }>();
  const [saving, setSaving] = useState(false);
  const [failed, setFailed] = useState(false);
  return (
    <ResponsiveModal open title="上传制成品" onCancel={cancel} okText="上传"
      confirmLoading={saving} onOk={form.submit} closable={!saving}
      keyboard={!saving} maskClosable={!saving} cancelButtonProps={{ disabled: saving }}>
      <Form form={form} layout="vertical" initialValues={{ platform: 'android', channel: 'build' }}
        onFinish={async ({ files, ...fields }) => {
          const file = files[0]?.originFileObj;
          if (!file || saving) return;
          setSaving(true);
          setFailed(false);
          try {
            await artifactsApi(workspaceId).upload({ ...fields, file });
            message.success('制成品已上传');
            complete();
          } catch {
            setFailed(true);
          } finally {
            setSaving(false);
          }
        }}>
        <Form.Item name="files" valuePropName="fileList" getValueFromEvent={(e) => e.fileList}
          rules={[{ required: true, message: '请选择文件' }]}>
          <Upload.Dragger beforeUpload={() => false} maxCount={1}>
            <CloudUploadOutlined /> 点击或拖入安装包、压缩包或报告
          </Upload.Dragger>
        </Form.Item>
        <Form.Item name="version" label="版本号" rules={required}>
          <Input placeholder="例如 1.0.1-rc1" />
        </Form.Item>
        <Form.Item name="platform" label="平台"><Select options={options(platforms)} /></Form.Item>
        <Form.Item name="channel" label="可见范围">
          <Select options={[
            { value: 'build', label: channels.build + '（仅研发成员）' },
            { value: 'prerelease', label: channels.prerelease + '（测试人员也可下载）' },
          ]} />
        </Form.Item>
        <Form.Item name="taskId" label="关联任务（选填）"><Input placeholder="任务 ID" /></Form.Item>
        <Form.Item name="commitSha" label="代码提交（选填）"><Input placeholder="Git 提交哈希" /></Form.Item>
      </Form>
      {failed && <Alert type="error" showIcon message="上传未完成，请检查文件与网络后重新上传。" />}
    </ResponsiveModal>
  );
}

export function PublishRelease({ workspaceId, cancel, complete, manager, files }:
  DialogProps & { manager: boolean; files: Artifact[] }) {
  const [form] = Form.useForm<Omit<ReleaseDraft, 'artifactIds'>>();
  const [saving, setSaving] = useState(false);
  const [failed, setFailed] = useState(false);
  return (
    <ResponsiveModal open title="发布版本" onCancel={cancel} okText="确认发布"
      confirmLoading={saving} onOk={form.submit} closable={!saving}
      keyboard={!saving} maskClosable={!saving} cancelButtonProps={{ disabled: saving }}>
      <Form form={form} layout="vertical" initialValues={{ isPrerelease: true }}
        onFinish={async (values) => {
          if (saving) return;
          setSaving(true);
          setFailed(false);
          try {
            await artifactsApi(workspaceId).publish({
              ...values,
              isPrerelease: !manager || values.isPrerelease,
              artifactIds: files.map((item) => item.artifactId),
            });
            message.success('版本已发布');
            complete();
          } catch {
            setFailed(true);
          } finally {
            setSaving(false);
          }
        }}>
        {manager ? (
          <Form.Item label="发布范围" name="isPrerelease">
            <Radio.Group options={[
              { value: true, label: '预发布 · 供测试和研发成员下载' },
              { value: false, label: '正式版 · 供所有成员下载' },
            ]} />
          </Form.Item>
        ) : <p>将发布预发布版本，供测试和研发成员下载。</p>}
        <Form.Item name="tag" label="版本标记" rules={required}><Input placeholder="例如 v1.0.1" /></Form.Item>
        <Form.Item name="title" label="版本名称" rules={required}><Input /></Form.Item>
        <Form.Item label="包含的制成品">
          {files.map((item) => <div key={item.artifactId}>{item.name} · {item.version}</div>)}
        </Form.Item>
        <Form.Item name="notesMarkdown" label="更新说明（选填）"><Input.TextArea rows={4} /></Form.Item>
      </Form>
      {failed && <Alert type="error" showIcon message="发布未完成，请检查版本标记与所选文件后重新发布。" />}
    </ResponsiveModal>
  );
}

export function ShareArtifact({ workspaceId, cancel, artifact }:
  Omit<DialogProps, 'complete'> & { artifact: Artifact }) {
  const [form] = Form.useForm<{ minutes: number; maxDownloads: number }>();
  const [link, setLink] = useState<ShareLink>();
  const [saving, setSaving] = useState(false);
  const [failed, setFailed] = useState(false);
  const api = artifactsApi(workspaceId);
  const revoke = async () => {
    if (!link || saving) return;
    setSaving(true);
    setFailed(false);
    try {
      await api.revoke(artifact.artifactId, link.shareId);
      message.success('外链已停用');
      cancel();
    } catch {
      setFailed(true);
    } finally {
      setSaving(false);
    }
  };
  return (
    <ResponsiveModal open title="限时外链" cancelText="关闭" onCancel={cancel}
      okText={link ? '停用外链' : '生成外链'} okButtonProps={{ danger: !!link }}
      confirmLoading={saving} onOk={link ? revoke : form.submit} closable={!saving}
      keyboard={!saving} maskClosable={!saving} cancelButtonProps={{ disabled: saving }}>
      <Typography.Paragraph strong>{artifact.name}</Typography.Paragraph>
      {link ? (
        <Space direction="vertical">
          <QRCode value={link.url} type="svg" />
          <Typography.Text copyable>{link.url}</Typography.Text>
          <Typography.Text>到期时间 {new Date(link.expiresAtUtc).toLocaleString()}</Typography.Text>
          <Typography.Text type="secondary">关闭后不再显示此链接，请先复制保存。</Typography.Text>
        </Space>
      ) : (
        <Form layout="vertical" form={form} initialValues={{ minutes: 30, maxDownloads: 5 }}
          onFinish={async ({ minutes, maxDownloads }) => {
            if (saving) return;
            setSaving(true);
            setFailed(false);
            try {
              const expires = new Date(Date.now() + minutes * 60000).toISOString();
              const result = await api.share(artifact.artifactId, expires, maxDownloads);
              setLink({ ...result, url: publicLink(result) });
            } catch {
              setFailed(true);
            } finally {
              setSaving(false);
            }
          }}>
          <Alert type="warning" showIcon message="拿到链接的人无需登录即可下载，请仅分享给可信人员。" />
          <Form.Item label="有效期（分钟）" name="minutes" rules={[{ required: true, type: 'integer', min: 1 }]}>
            <InputNumber min={1} precision={0} />
          </Form.Item>
          <Form.Item label="最多下载次数" name="maxDownloads" rules={[{ required: true, type: 'integer', min: 1 }]}>
            <InputNumber min={1} precision={0} />
          </Form.Item>
        </Form>
      )}
      {failed && <Alert type="error" message="外链操作未完成，请检查连接后重试。"
        action={<Button onClick={link ? revoke : form.submit}>重试</Button>} />}
    </ResponsiveModal>
  );
}
