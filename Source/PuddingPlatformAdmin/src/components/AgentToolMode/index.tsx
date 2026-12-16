import { Checkbox, Form, Input, Radio, Select, Space, Switch, Typography } from 'antd';
import * as React from 'react';
import type { AgentToolCalling } from '@/services/platform/api';

const label = '编程式工具调用（PTC）';
const defaults = { directories: [], textSearch: true, fileSearch: true, maxParallelSubCalls: 4 };
type Settings = NonNullable<AgentToolCalling['workspace']>;

function problem(value: AgentToolCalling | undefined, providerId?: string) {
  if (!value || value.mode === 'native') return;
  if (providerId !== 'deepseek') return '请将对话模型切换到 DeepSeek，或关闭此开关。';
  if (value.managed) return;
  const paths = value.workspace?.directories ?? [];
  if (!paths.length || paths.length > 16) return '请填写 1 到 16 个工作区内的相对目录（. 表示整个工作区）。';
  const seen: string[] = [];
  for (const path of paths) {
    if (path === '.') {
      if (paths.length > 1) return '选择整个工作区（.）时不能再选其他目录。';
      continue;
    }
    const parts = path.split('/');
    if (path.length > 200 || parts.length > 20 || parts.some(part =>
      !/^[\p{L}\p{Nd}_-][\p{L}\p{Nd}_. -]{0,119}$/u.test(part)
        || part.includes('..') || /[. ]$/.test(part))) {
      return '请用 / 分隔相对目录，例如 src/lib。不能填写绝对路径或上级目录。';
    }
    const key = path.toLowerCase() + '/';
    if (seen.some(other => other.startsWith(key) || key.startsWith(other))) {
      return '请移除重复或相互包含的目录。';
    }
    seen.push(key);
  }
  return undefined;
}

function ToolModeControl({ id, value, onChange, providerId }: {
  id?: string;
  value?: AgentToolCalling;
  onChange?: (next: AgentToolCalling) => void;
  providerId?: string;
}) {
  const mode = value?.mode ?? 'native';
  const enabled = mode !== 'native';
  const workspace = value?.workspace ?? defaults;
  const managed = value?.managed === true;
  const setMode = (next: AgentToolCalling['mode']) =>
    onChange?.({ mode: next, managed, workspace: managed || next === 'native' ? null : workspace });
  const update = (patch: Partial<Settings>) =>
    onChange?.({ mode, managed, workspace: { ...workspace, ...patch } });

  return (
    <Space direction="vertical" size={8} style={{ width: '100%' }}>
      <Space wrap>
        <Switch id={id} aria-label={label} checked={enabled}
          checkedChildren="开" unCheckedChildren="关"
          onChange={checked => setMode(checked ? 'hybrid' : 'native')} />
        <Typography.Text type="secondary">让 DeepSeek 并行检索源码</Typography.Text>
      </Space>
      {enabled && providerId === 'deepseek' && (
        <>
          <Radio.Group aria-label="调用模式" value={mode} onChange={e => setMode(e.target.value)}>
            <Radio.Button value="hybrid">混合</Radio.Button>
            <Radio.Button value="ptc">仅 PTC</Radio.Button>
          </Radio.Group>
          <Typography.Text type="secondary">
            {mode === 'hybrid'
              ? '模型可在每轮选择 PTC 或常规工具。常规工具仍按原有权限和审批规则执行。'
              : '模型只能使用 PTC 读取和检索授权范围内的文件。'}
          </Typography.Text>
          {managed ? <div>只读范围由管理员统一设置。</div> : (
            <>
              <label htmlFor={id + '_paths'}>PTC 只读目录</label>
              <Input.TextArea id={id + '_paths'} aria-label="PTC 只读目录"
                placeholder="工作区内的相对目录，每行一个，例如 src/lib"
                autoSize={{ minRows: 2, maxRows: 8 }}
                value={workspace.directories.join('\n')}
                onChange={e => update({ directories: e.target.value.split('\n') })} />
              <Typography.Text type="secondary">
                仅填写可分享给 DeepSeek 的工作区目录，最多 16 个；. 表示整个工作区。请避开配置和敏感文件。
              </Typography.Text>
              <details>
                <summary style={{ cursor: 'pointer' }}>搜索与并发设置</summary>
                <Space direction="vertical" size={6} style={{ marginTop: 8 }}>
                  <Checkbox checked={workspace.textSearch}
                    onChange={e => update({ textSearch: e.target.checked })}>搜索文本</Checkbox>
                  <Checkbox checked={workspace.fileSearch}
                    onChange={e => update({ fileSearch: e.target.checked })}>搜索文件名</Checkbox>
                  <Space>
                    同时调用的工具数
                    <Select aria-label="同时调用的工具数" style={{ width: 72 }}
                      value={workspace.maxParallelSubCalls}
                      options={[1, 2, 3, 4].map(n => ({ value: n, label: n }))}
                      onChange={n => update({ maxParallelSubCalls: n })} />
                  </Space>
                </Space>
              </details>
            </>
          )}
          <Typography.Text type="secondary">
            保存后请新建会话。若 Chat 受限，请联系管理员检查工作区的“渠道信任”设置。
          </Typography.Text>
        </>
      )}
    </Space>
  );
}

export default function AgentToolModeField({ providerId, modelField }: {
  providerId?: string;
  modelField: 'model' | 'preferredProviderId';
}) {
  return (
    <Form.Item label={label} name="toolCalling" dependencies={[modelField]}
      validateTrigger="onChange"
      rules={[{ validator: async (_, value?: AgentToolCalling) => {
        const error = problem(value, providerId);
        if (error) throw new Error(error);
      } }]}>
      <ToolModeControl providerId={providerId} />
    </Form.Item>
  );
}
