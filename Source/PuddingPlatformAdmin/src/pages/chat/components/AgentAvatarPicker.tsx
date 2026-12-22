import { errorContent } from '@/components/RecoveryMessage';
import {
  CheckCircleFilled,
  SearchOutlined,
  UploadOutlined,
} from '@ant-design/icons';
import { Alert, Button, Input, Modal, Spin, theme, message } from 'antd';
import * as React from 'react';
import { useEffect, useRef, useState } from 'react';
import type {
  AgentAvatarDto,
  WorkspaceAgentDto,
} from '@/services/platform/api';
import {
  deleteWorkspaceAgentAvatar,
  listAgentAvatars,
  setWorkspaceAgentAvatar,
  uploadWorkspaceAgentAvatar,
} from '@/services/platform/api';
import { getAgentName } from '../hooks/useChatState';
import { ProfileAvatar } from './ProfileAvatar';
import { isDefaultNeutralAvatar } from './agentSource';

const categories = {
  bot: '豆豆眼',
  model: '模型',
  cli: '命令行',
  style: '风格',
  classic: '经典',
};
type Category = keyof typeof categories;

function categoryOf(id?: string | null): Category {
  if (id?.startsWith('bot-')) return 'bot';
  if (id?.startsWith('model-')) return 'model';
  if (id?.startsWith('cli-')) return 'cli';
  if (id?.startsWith('style-')) return 'style';
  return 'classic';
}

type Choice =
  | { kind: 'preset'; item: AgentAvatarDto }
  | { kind: 'upload'; file: File; url: string }
  | { kind: 'reset' };

interface Props {
  workspaceId: string;
  agent: WorkspaceAgentDto;
  onClose: () => void;
  onUpdated?: (agent: WorkspaceAgentDto) => void;
}

export default function AgentAvatarPicker({
  workspaceId,
  agent,
  onClose,
  onUpdated,
}: Props) {
  const { token } = theme.useToken();
  const fileInput = useRef<HTMLInputElement>(null);
  const grid = useRef<HTMLDivElement>(null);
  const currentId = isDefaultNeutralAvatar(agent.avatarId, agent.avatarUrl)
    ? undefined
    : agent.avatarId;
  const [category, setCategory] = useState<Category>(
    currentId ? categoryOf(currentId) : 'bot',
  );
  const [query, setQuery] = useState('');
  const [catalog, setCatalog] = useState<AgentAvatarDto[]>();
  const [retry, setRetry] = useState(0);
  const [choice, setChoice] = useState<Choice>();
  const [saving, setSaving] = useState(false);
  const [error, setError] = useState('');

  useEffect(() => {
    let active = true;
    setCatalog(undefined);
    listAgentAvatars(true)
      .then((items) => {
        if (!active) return;
        setCatalog(
          items
            .filter(
              (item) =>
                item.isEnabled &&
                item.url &&
                !isDefaultNeutralAvatar(item.avatarId, item.url),
            )
            .sort((a, b) => a.sortOrder - b.sortOrder),
        );
      })
      .catch(() => {
        if (active) setCatalog([]);
      });
    return () => {
      active = false;
    };
  }, [retry]);

  useEffect(
    () => () => {
      if (choice?.kind === 'upload') URL.revokeObjectURL(choice.url);
    },
    [choice],
  );

  useEffect(() => {
    if (grid.current) grid.current.scrollTop = 0;
  }, [category, query]);

  const keyword = query.trim().toLowerCase();
  const results = catalog?.filter((item) =>
    keyword
      ? [
          item.name,
          item.avatarId,
          item.recommendedUse,
          categories[categoryOf(item.avatarId)],
        ].some((text) => text?.toLowerCase().includes(keyword))
      : categoryOf(item.avatarId) === category,
  );
  const selectedId =
    choice?.kind === 'preset'
      ? choice.item.avatarId
      : choice
        ? undefined
        : currentId;
  const selectedItem = catalog?.find((item) => item.avatarId === selectedId);
  const preview = !choice
    ? agent
    : {
        ...agent,
        avatarId: selectedId,
        avatarUrl: choice.kind === 'upload' ? choice.url : selectedItem?.url,
      };
  const title =
    choice?.kind === 'upload'
      ? choice.file.name
      : choice?.kind === 'reset'
        ? '默认头像'
        : (selectedItem?.name ?? '当前头像');

  function select(next: Choice) {
    setError('');
    setChoice(next);
  }

  function selectFile(event: React.ChangeEvent<HTMLInputElement>) {
    const file = event.target.files?.[0];
    event.target.value = '';
    if (!file) return;
    if (
      !['image/png', 'image/jpeg', 'image/webp'].includes(file.type) ||
      !file.size ||
      file.size > 2 * 1024 * 1024
    ) {
      setError('请选择不超过 2 MB 的 PNG、JPG 或 WebP 图片。');
      return;
    }
    select({ kind: 'upload', file, url: URL.createObjectURL(file) });
  }

  async function save() {
    if (!choice || saving) return;
    setSaving(true);
    setError('');
    try {
      const updated =
        choice.kind === 'preset'
          ? await setWorkspaceAgentAvatar(
              workspaceId,
              agent.agentId,
              choice.item.avatarId,
            )
          : choice.kind === 'upload'
            ? await uploadWorkspaceAgentAvatar(
                workspaceId,
                agent.agentId,
                choice.file,
              )
            : await deleteWorkspaceAgentAvatar(workspaceId, agent.agentId);
      onUpdated?.({
        ...agent,
        avatarId: updated.avatarId,
        avatarUrl: updated.avatarUrl,
      });
      message.success('头像已保存');
      onClose();
    } catch {
      setError('头像保存失败，请重试或换一张图片。');
      setSaving(false);
    }
  }

  return (
    <div onClick={(event) => event.stopPropagation()}>
      <Modal
        open
        centered
        width={580}
        zIndex={2200}
        title="更换头像"
        styles={{
          body: { maxHeight: 'calc(100dvh - 160px)', overflowY: 'auto' },
        }}
        onCancel={() => {
          if (!saving) onClose();
        }}
        closable={!saving}
        cancelButtonProps={{ disabled: saving }}
        okText="保存头像"
        cancelText="取消"
        okButtonProps={{
          disabled:
            !choice || (choice.kind === 'preset' && selectedId === currentId),
        }}
        confirmLoading={saving}
        onOk={save}
      >
        <div
          style={{
            display: 'flex',
            alignItems: 'center',
            flexWrap: 'wrap',
            gap: 12,
            padding: '10px 0 16px',
          }}
        >
          <ProfileAvatar agent={preview} size={64} />
          <div
            style={{ flex: '1 1 130px', minWidth: 0, overflowWrap: 'anywhere' }}
            aria-live="polite"
          >
            <strong>{title}</strong>
            <div style={{ fontSize: 12, color: token.colorTextSecondary }}>
              {getAgentName(agent)}
            </div>
          </div>
          <div style={{ display: 'flex', gap: 4 }}>
            <input
              ref={fileInput}
              type="file"
              accept="image/png,image/jpeg,image/webp"
              hidden
              onChange={selectFile}
            />
            <Button
              icon={<UploadOutlined />}
              title="支持 PNG、JPG 或 WebP，最大 2 MB"
              onClick={() => fileInput.current?.click()}
              disabled={saving}
            >
              本地上传
            </Button>
            <Button
              type="text"
              disabled={saving}
              onClick={() => select({ kind: 'reset' })}
            >
              恢复默认
            </Button>
          </div>
        </div>
        {error && (
          <Alert
            type="error"
            showIcon
            message={errorContent(error)}
            style={{ marginBottom: 10 }}
          />
        )}
        <Input
          aria-label="搜索全部头像"
          placeholder="搜索全部头像，例如 Qwen、Codex、水墨"
          allowClear
          prefix={
            <SearchOutlined style={{ color: token.colorTextSecondary }} />
          }
          value={query}
          onChange={(event) => setQuery(event.target.value)}
        />
        <div
          style={{
            display: 'flex',
            gap: 4,
            flexWrap: 'wrap',
            margin: '12px 0',
          }}
        >
          {(Object.keys(categories) as Category[]).map((key) => (
            <Button
              key={key}
              size="small"
              type={!keyword && category === key ? 'primary' : 'text'}
              aria-pressed={!keyword && category === key}
              onClick={() => {
                setCategory(key);
                setQuery('');
              }}
            >
              {categories[key]}
            </Button>
          ))}
        </div>
        {!catalog ? (
          <div style={{ textAlign: 'center', padding: 40 }}>
            <Spin />
          </div>
        ) : !catalog.length ? (
          <Alert
            type="warning"
            message="暂时没有可用的预设头像，可先上传本地图片。"
            action={
              <Button onClick={() => setRetry(retry + 1)}>重新加载</Button>
            }
          />
        ) : !results?.length ? (
          <Alert
            type="info"
            message={keyword ? '没找到匹配的头像' : '这个分类暂时没有头像'}
            action={
              <Button
                onClick={() => {
                  setQuery('');
                  setCategory(categoryOf(catalog[0].avatarId));
                }}
              >
                浏览头像
              </Button>
            }
          />
        ) : (
          <div
            ref={grid}
            style={{
              display: 'grid',
              gridTemplateColumns: 'repeat(auto-fill,minmax(80px,1fr))',
              gap: 6,
              maxHeight: 'min(40dvh, 348px)',
              overflowY: 'auto',
              padding: 2,
            }}
          >
            {results.map((item) => {
              const active = item.avatarId === selectedId;
              return (
                <button
                  key={item.avatarId}
                  type="button"
                  aria-label={item.name}
                  aria-pressed={active}
                  disabled={saving}
                  onClick={() => select({ kind: 'preset', item })}
                  style={{
                    display: 'flex',
                    flexDirection: 'column',
                    alignItems: 'center',
                    gap: 6,
                    padding: '8px 4px',
                    borderRadius: token.borderRadiusLG,
                    cursor: 'pointer',
                    position: 'relative',
                    border:
                      '1px solid ' +
                      (active ? token.colorPrimary : 'transparent'),
                    background: active
                      ? token.colorPrimaryBg
                      : token.colorFillQuaternary,
                    color: token.colorText,
                    fontSize: 12,
                    lineHeight: 1.35,
                    overflowWrap: 'anywhere',
                  }}
                >
                  <img
                    width={58}
                    height={58}
                    alt=""
                    src={item.url}
                    style={{ borderRadius: '50%', objectFit: 'cover' }}
                  />
                  {keyword ? item.name : item.name.replace(/^豆豆眼 · /, '')}
                  {active && (
                    <CheckCircleFilled
                      style={{
                        position: 'absolute',
                        top: 4,
                        right: 4,
                        color: token.colorPrimary,
                        fontSize: 16,
                        background: token.colorBgContainer,
                        borderRadius: '50%',
                      }}
                    />
                  )}
                </button>
              );
            })}
          </div>
        )}
      </Modal>
    </div>
  );
}
