import React, { useState } from 'react';
import {
  Button,
  Checkbox,
  Input,
  Modal,
  Space,
  Tag,
  Typography,
  Alert,
} from 'antd';
import type { StageChecklistItemDto as Item } from '@/services/taskStageV2Api';

export function StageChecklist({
  items,
  disabled,
  save,
}: {
  items: Item[];
  disabled: boolean;
  save: (item: Item) => Promise<boolean>;
}) {
  const [draft, edit] = useState<Item>();
  const required = items.filter((i) => i.required);
  const incomplete =
    !!draft?.checked && draft.required && !draft.evidence?.trim();
  const conflict = draft && items.find((i) => i.itemId === draft.itemId);
  const changed =
    draft && (!conflict || conflict.checkedAtUtc !== draft.checkedAtUtc);
  return (
    <div style={{ marginTop: 12 }}>
      <Typography.Text strong>
        检查清单 · 必选已完成{' '}
        {required.filter((i) => i.checked && i.evidence?.trim()).length}/
        {required.length}
      </Typography.Text>
      {items.map((item) => (
        <div
          key={item.itemId}
          style={{ marginBlock: 8, overflowWrap: 'anywhere' }}
        >
          <Space size={4} wrap>
            <Checkbox
              disabled={disabled}
              checked={item.checked}
              onChange={(e) => edit({ ...item, checked: e.target.checked })}
            >
              {item.title}
            </Checkbox>
            <Tag color={item.source === 'rule_pack' ? 'purple' : undefined}>
              {
                { builtin: '内置', rule_pack: '规则包', custom: '自定义' }[
                  item.source
                ]
              }
            </Tag>
            {item.required && (
              <Typography.Text type="secondary">必选</Typography.Text>
            )}
            {!disabled && (
              <Button size="small" type="link" onClick={() => edit(item)}>
                {item.evidence ? '编辑证据' : '补充证据'}
              </Button>
            )}
          </Space>
          {item.evidence && (
            <details style={{ marginInlineStart: 24 }}>
              <summary style={{ cursor: 'pointer' }}>查看证据</summary>
              <div style={{ whiteSpace: 'pre-wrap' }}>{item.evidence}</div>
            </details>
          )}
        </div>
      ))}
      {draft && (
        <Modal
          open
          title={draft.title}
          okText="保存检查结果"
          cancelText="取消"
          onCancel={() => edit(undefined)}
          okButtonProps={{ disabled: disabled || incomplete || !!changed }}
          onOk={async () => {
            if (
              !disabled &&
              !incomplete &&
              !changed &&
              (await save({
                ...draft,
                evidence: draft.evidence?.trim() || null,
              }))
            )
              edit(undefined);
          }}
        >
          {changed && (
            <Alert type="warning" message="检查项已更新，请取消后重新打开。" />
          )}
          <Checkbox
            checked={draft.checked}
            onChange={(e) => edit({ ...draft, checked: e.target.checked })}
          >
            已完成
          </Checkbox>
          <Input.TextArea
            autoFocus
            rows={4}
            style={{ marginTop: 10 }}
            aria-label="检查证据"
            value={draft.evidence ?? ''}
            placeholder="填写证据摘要、链接或命令结果"
            onChange={(e) => edit({ ...draft, evidence: e.target.value })}
          />
          {incomplete && (
            <Typography.Text type="danger">
              必选项需要填写证据。
            </Typography.Text>
          )}
        </Modal>
      )}
    </div>
  );
}
