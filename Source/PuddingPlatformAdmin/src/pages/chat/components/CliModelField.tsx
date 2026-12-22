import { plainText } from '@/taskPresentation';
import { ReloadOutlined } from '@ant-design/icons';
import { Alert, Button, Form, Select } from 'antd';
import React, { useEffect, useRef, useState } from 'react';

const SONNET_PRIORITY = [
  'claude-sonnet-5-5-high',
  'claude-sonnet-5-5-medium',
  'claude-sonnet-5-5-low',
];

export function isRecommendedCliModel(id: string): boolean {
  return id.toLowerCase().startsWith('claude-sonnet-5-5');
}

function modelSortRank(id: string): [number, number] {
  const lower = id.toLowerCase();
  const preferredIndex = SONNET_PRIORITY.indexOf(lower);
  if (preferredIndex !== -1) return [0, preferredIndex];
  if (lower.startsWith('claude-sonnet-5-5')) return [0, SONNET_PRIORITY.length];
  if (lower.startsWith('claude-opus-5-5')) return [2, 0];
  return [1, 0];
}

export function sortCliModelEntries(entries: [string, string][]): [string, string][] {
  return entries
    .map((entry, index) => ({ entry, index, rank: modelSortRank(entry[0]) }))
    .sort((a, b) => a.rank[0] - b.rank[0] || a.rank[1] - b.rank[1] || a.index - b.index)
    .map((item) => item.entry);
}

export function formatCliModelOptions(
  choices: Record<string, string>,
  currentValue: string | undefined,
  sourceLabel: string,
  search: string,
): Array<{ value: string; label: string }> {
  const models = sortCliModelEntries(Object.entries(choices)).map(([id, name]) => ({
    value: id,
    label: isRecommendedCliModel(id) ? `${name} · 推荐` : name,
  }));
  if (currentValue && !Object.hasOwn(choices, currentValue)) {
    models.unshift({ value: currentValue, label: currentValue });
  }
  const query = search.trim();
  const options = [{ value: '', label: `跟随${sourceLabel}默认模型` }, ...models].filter((item) =>
    [item.label, item.value].some((s) => s.toLowerCase().includes(query.toLowerCase())),
  );
  if (/^[\w][\w./:+-]{0,127}$/.test(query) && !options.length) {
    options.push({ value: query, label: `使用「${query}」` });
  }
  return options;
}

function describeCliModelsError(err: unknown, sourceLabel: string): string {
  const response = (err as { response?: { status?: number; data?: { message?: string } } } | null)?.response;
  const serverMsg = response?.data?.message?.trim();
  if (serverMsg) return serverMsg;
  const status = response?.status;
  if (status === 403) return `当前账号无权读取${sourceLabel}模型列表`;
  if (status === 504) return `读取${sourceLabel}模型列表超时`;
  if (status && status >= 500) return `${sourceLabel}模型列表服务暂不可用（HTTP ${status}）`;
  const errMsg = err instanceof Error ? err.message.trim() : '';
  return errMsg || `无法连接${sourceLabel}获取模型列表`;
}

export interface CliModelFieldProps {
  fieldName?: string;
  sourceLabel: string;
  loadKey: string;
  fetchModels: (signal: AbortSignal, options: { refresh: boolean }) => Promise<Record<string, string>>;
  extraHint?: string;
}

export default function CliModelField({
  fieldName = 'model',
  sourceLabel,
  loadKey,
  fetchModels,
  extraHint = '下一条消息生效，之前的回复保留原模型。',
}: CliModelFieldProps) {
  const [choices, setChoices] = useState<Record<string, string>>({});
  const [loading, setLoading] = useState(true);
  const [loadError, setLoadError] = useState('');
  const [revision, setRevision] = useState(0);
  const [search, setSearch] = useState('');
  const fetchRef = useRef(fetchModels);
  fetchRef.current = fetchModels;
  const value = Form.useWatch(fieldName) as string | undefined;

  useEffect(() => {
    const controller = new AbortController();
    const isRefresh = revision > 0;
    setLoading(true);
    setLoadError('');
    setChoices({});
    Promise.resolve()
      .then(() => fetchRef.current(controller.signal, { refresh: isRefresh }))
      .then((items) => {
        if (controller.signal.aborted) return;
        const normalized = items && typeof items === 'object' ? items : {};
        setChoices(normalized);
        if (!Object.keys(normalized).length) {
          setLoadError(`${sourceLabel} 未返回可用模型`);
        }
      })
      .catch((err) => {
        if (controller.signal.aborted) return;
        setChoices({});
        setLoadError(describeCliModelsError(err, sourceLabel));
      })
      .finally(() => {
        if (!controller.signal.aborted) setLoading(false);
      });
    return () => controller.abort();
  }, [loadKey, revision, sourceLabel]);

  const options = formatCliModelOptions(choices, value, sourceLabel, search);
  const hasModels = Object.keys(choices).length > 0;

  return (
    <Form.Item
      label={`对话模型 · ${sourceLabel}`}
      htmlFor={fieldName}
      extra={
        <>
          <div style={{ display: 'flex', alignItems: 'center', justifyContent: 'space-between', gap: 8 }}>
            <span>{loading ? `正在读取${sourceLabel}模型列表，请稍候…` : extraHint}</span>
            {!loading && hasModels && (
              <Button
                type="link"
                size="small"
                icon={<ReloadOutlined />}
                onClick={() => setRevision((n) => n + 1)}
                style={{ paddingInline: 0 }}
              >
                刷新
              </Button>
            )}
          </div>
          {!loading && loadError && (
            <Alert
              type="warning"
              showIcon
              style={{ marginTop: 6 }}
              message={`没能读取模型列表：${plainText(loadError)}。可以输入模型名称或点击重试。`}
              action={
                <Button type="link" size="small" onClick={() => setRevision((n) => n + 1)}>
                  重试
                </Button>
              }
            />
          )}
        </>
      }
    >
      <Form.Item name={fieldName} noStyle>
        <Select
          showSearch
          loading={loading}
          options={options}
          filterOption={false}
          searchValue={search}
          onSearch={setSearch}
          onChange={() => setSearch('')}
          onOpenChange={(open) => {
            if (!open) setSearch('');
          }}
          notFoundContent={loading ? '正在读取模型列表…' : '请检查名称，或清空搜索查看全部模型'}
          placeholder={loading ? `正在读取${sourceLabel}模型…` : '选择或输入模型名称'}
        />
      </Form.Item>
    </Form.Item>
  );
}
