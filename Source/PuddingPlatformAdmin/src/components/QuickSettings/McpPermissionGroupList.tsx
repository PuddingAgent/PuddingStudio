import { LockOutlined } from '@ant-design/icons';
import { Checkbox, Tag } from 'antd';
import * as React from 'react';
import { MCP_PERMISSION_GROUPS } from '@/services/platform/mcpBindingsApi';
import type { McpPermissionGroup } from '@/services/platform/mcpBindingsApi';
import {
  FUTURE_REMOTE_TOOL_PACKS,
  MCP_PERMISSION_OPTIONS,
  normalizeMcpPermissions,
} from './mcpPayload';

export interface McpPermissionGroupListProps {
  value: readonly string[];
  disabled?: boolean;
  onChange: (next: McpPermissionGroup[]) => void;
  showFuturePacks?: boolean;
}

export const McpPermissionGroupList: React.FC<McpPermissionGroupListProps> = ({
  value,
  disabled = false,
  onChange,
  showFuturePacks = true,
}) => {
  const active = new Set(normalizeMcpPermissions(value));

  const handleToggle = (key: McpPermissionGroup, checked: boolean) => {
    if (key === MCP_PERMISSION_GROUPS.IDENTITY) return;
    const next = new Set(active);
    if (checked) next.add(key);
    else next.delete(key);
    onChange(normalizeMcpPermissions(Array.from(next)));
  };

  return (
    <div>
      <fieldset
        className="qs-perm-list"
        aria-label="MCP 权限分组"
        style={{ border: 0, padding: 0, margin: 0 }}
      >
        {MCP_PERMISSION_OPTIONS.map((opt) => {
          const checked = active.has(opt.key);
          const locked = Boolean(opt.locked);
          return (
            <div key={opt.key} className="qs-perm-row">
              <Checkbox
                checked={checked}
                disabled={disabled || locked}
                aria-label={opt.title}
                onChange={(e) => handleToggle(opt.key, e.target.checked)}
              />
              <div className="qs-perm-body">
                <div className="qs-perm-title-row">
                  <span>{opt.title}</span>
                  {locked && (
                    <Tag icon={<LockOutlined />} bordered={false}>
                      必选
                    </Tag>
                  )}
                  {!locked && opt.defaultEnabled && (
                    <Tag color="blue" bordered={false}>
                      默认开
                    </Tag>
                  )}
                  {!locked && !opt.defaultEnabled && (
                    <Tag bordered={false}>默认关</Tag>
                  )}
                </div>
                <div className="qs-perm-desc">{opt.description}</div>
                {opt.caution && (
                  <div className="qs-perm-caution">{opt.caution}</div>
                )}
              </div>
            </div>
          );
        })}
      </fieldset>

      {showFuturePacks && (
        <details style={{ marginTop: 10 }}>
          <summary
            style={{
              cursor: 'pointer',
              fontSize: 12,
              color: 'var(--pudding-chat-text-muted, #64748b)',
            }}
          >
            远端模式即将支持（二期预留）
          </summary>
          <div className="qs-perm-list" style={{ marginTop: 8 }}>
            {FUTURE_REMOTE_TOOL_PACKS.map((pack) => (
              <div key={pack.key} className="qs-perm-row" style={{ opacity: 0.7 }}>
                <Checkbox checked={false} disabled aria-label={pack.title} />
                <div className="qs-perm-body">
                  <div className="qs-perm-title-row">
                    <span>{pack.title}</span>
                    <Tag bordered={false}>即将支持</Tag>
                  </div>
                  <div className="qs-perm-desc">{pack.description}</div>
                </div>
              </div>
            ))}
          </div>
        </details>
      )}
    </div>
  );
};

export default McpPermissionGroupList;
