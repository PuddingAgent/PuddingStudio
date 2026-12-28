import { ResponsiveModal as Modal } from '@/components/ResponsiveOverlay';
import {
  ApiOutlined,
  BellOutlined,
  SettingOutlined,
  SlidersOutlined,
} from '@ant-design/icons';
import { App, Empty, Tag, Typography } from 'antd';
import * as React from 'react';
import { useCallback, useEffect, useMemo, useState } from 'react';
import { McpSharePanel } from './McpSharePanel';
import './QuickSettingsModal.less';

const { Text } = Typography;

export type QuickSettingsSectionId = 'mcp' | 'general' | 'notifications' | (string & {});

export interface QuickSettingsSectionItem {
  id: QuickSettingsSectionId;
  label: string;
  icon?: React.ReactNode;
  group?: 'primary' | 'upcoming';
  badge?: string;
  render: () => React.ReactNode;
}

export interface QuickSettingsModalProps {
  open: boolean;
  onClose: () => void;
  workspaceId: string;
  workspaceName?: string;
  initialSection?: QuickSettingsSectionId;
  initialAgentId?: string;
  extraSections?: QuickSettingsSectionItem[];
}

const RESERVED_SECTIONS: QuickSettingsSectionItem[] = [
  {
    id: 'general',
    label: '工作区常规',
    icon: <SlidersOutlined />,
    group: 'upcoming',
    badge: '预留',
    render: () => (
      <div className="qs-card" style={{ padding: '36px 20px', textAlign: 'center' }}>
        <Empty
          image={Empty.PRESENTED_IMAGE_SIMPLE}
          description={
            <div>
              <div style={{ fontWeight: 600, marginBottom: 4 }}>
                工作区高频设置（预留分栏）
              </div>
              <Text type="secondary" style={{ fontSize: 12 }}>
                后续将把默认模型偏好、工作目录与常用参数收拢至此，保持桌面客户端式的即改即生效体验。
              </Text>
            </div>
          }
        />
      </div>
    ),
  },
  {
    id: 'notifications',
    label: '协作与提醒',
    icon: <BellOutlined />,
    group: 'upcoming',
    badge: '预留',
    render: () => (
      <div className="qs-card" style={{ padding: '36px 20px', textAlign: 'center' }}>
        <Empty
          image={Empty.PRESENTED_IMAGE_SIMPLE}
          description={
            <div>
              <div style={{ fontWeight: 600, marginBottom: 4 }}>
                协作与通知偏好（预留分栏）
              </div>
              <Text type="secondary" style={{ fontSize: 12 }}>
                后续将在此集中配置外部收件箱提醒、桌面通知与自动调度偏好。
              </Text>
            </div>
          }
        />
      </div>
    ),
  },
];

export const QuickSettingsModal: React.FC<QuickSettingsModalProps> = ({
  open,
  onClose,
  workspaceId,
  workspaceName,
  initialSection = 'mcp',
  initialAgentId,
  extraSections = [],
}) => {
  const [activeSection, setActiveSection] =
    useState<QuickSettingsSectionId>(initialSection);
  // Plaintext tokens live ONLY in active modal memory and are wiped on close or workspace change.
  const [sessionTokens, setSessionTokens] = useState<Record<string, string>>({});

  useEffect(() => {
    if (open) {
      setActiveSection(initialSection);
    } else {
      setSessionTokens({});
    }
  }, [open, initialSection]);

  useEffect(() => {
    setSessionTokens({});
  }, [workspaceId]);

  const handleTokenCaptured = useCallback((agentId: string, tokenOnce: string) => {
    setSessionTokens((prev) => ({ ...prev, [agentId]: tokenOnce }));
  }, []);

  const handleTokenCleared = useCallback((agentId: string) => {
    setSessionTokens((prev) => {
      if (!(agentId in prev)) return prev;
      const next = { ...prev };
      delete next[agentId];
      return next;
    });
  }, []);

  const handleClose = useCallback(() => {
    setSessionTokens({});
    onClose();
  }, [onClose]);

  const sections = useMemo<QuickSettingsSectionItem[]>(() => {
    const mcpSection: QuickSettingsSectionItem = {
      id: 'mcp',
      label: 'MCP 共享',
      icon: <ApiOutlined />,
      group: 'primary',
      render: () => (
        <McpSharePanel
          workspaceId={workspaceId}
          workspaceName={workspaceName}
          initialAgentId={initialAgentId}
          sessionTokens={sessionTokens}
          onTokenCaptured={handleTokenCaptured}
          onTokenCleared={handleTokenCleared}
        />
      ),
    };
    return [mcpSection, ...extraSections, ...RESERVED_SECTIONS];
  }, [
    workspaceId,
    workspaceName,
    initialAgentId,
    sessionTokens,
    handleTokenCaptured,
    handleTokenCleared,
    extraSections,
  ]);

  const primarySections = sections.filter((s) => s.group !== 'upcoming');
  const upcomingSections = sections.filter((s) => s.group === 'upcoming');
  const orderedSections = [...primarySections, ...upcomingSections];
  const current =
    sections.find((s) => s.id === activeSection) ?? sections[0];

  const handleNavKeyDown = (
    event: React.KeyboardEvent<HTMLButtonElement>,
    sectionId: QuickSettingsSectionId,
  ) => {
    const idx = orderedSections.findIndex((s) => s.id === sectionId);
    if (idx < 0) return;
    let nextIndex: number | null = null;
    if (event.key === 'ArrowDown' || event.key === 'ArrowRight') {
      nextIndex = (idx + 1) % orderedSections.length;
    } else if (event.key === 'ArrowUp' || event.key === 'ArrowLeft') {
      nextIndex = (idx - 1 + orderedSections.length) % orderedSections.length;
    } else if (event.key === 'Home') {
      nextIndex = 0;
    } else if (event.key === 'End') {
      nextIndex = orderedSections.length - 1;
    }
    if (nextIndex === null) return;
    event.preventDefault();
    const target = orderedSections[nextIndex];
    setActiveSection(target.id);
    const nav = event.currentTarget.closest('aside');
    const targetBtn = nav?.querySelector<HTMLButtonElement>(
      `button[data-section-id="${target.id}"]`,
    );
    targetBtn?.focus();
  };

  return (
    <Modal
      open={open}
      onCancel={handleClose}
      footer={null}
      width="min(920px, 94vw)"
      centered
      keyboard
      destroyOnHidden
      className="qs-modal"
      aria-label="快速设置"
    >
      <App>
        <div className="qs-shell" data-testid="quick-settings-modal">
          <aside className="qs-nav" aria-label="设置分类">
            <div className="qs-nav-header">
              <div className="qs-nav-title">
                <SettingOutlined style={{ marginRight: 6 }} />
                快速设置
              </div>
              <div className="qs-nav-subtitle" title={workspaceName || workspaceId}>
                {workspaceName || workspaceId}
              </div>
            </div>

            <div className="qs-nav-group">协作与接入</div>
            {primarySections.map((item) => {
              const isActive = item.id === current.id;
              return (
                <button
                  key={item.id}
                  type="button"
                  data-section-id={item.id}
                  aria-current={isActive ? 'page' : undefined}
                  className={`qs-nav-item${isActive ? ' qs-nav-item-active' : ''}`}
                  onClick={() => setActiveSection(item.id)}
                  onKeyDown={(e) => handleNavKeyDown(e, item.id)}
                >
                  {item.icon}
                  <span>{item.label}</span>
                  {item.badge && (
                    <span className="qs-nav-badge">{item.badge}</span>
                  )}
                </button>
              );
            })}

            {upcomingSections.length > 0 && (
              <>
                <div className="qs-nav-group">更多设置</div>
                {upcomingSections.map((item) => {
                  const isActive = item.id === current.id;
                  return (
                    <button
                      key={item.id}
                      type="button"
                      data-section-id={item.id}
                      aria-current={isActive ? 'page' : undefined}
                      className={`qs-nav-item qs-nav-item-planned${isActive ? ' qs-nav-item-active' : ''}`}
                      onClick={() => setActiveSection(item.id)}
                      onKeyDown={(e) => handleNavKeyDown(e, item.id)}
                    >
                      {item.icon}
                      <span>{item.label}</span>
                      {item.badge && (
                        <Tag
                          bordered={false}
                          style={{ marginInlineStart: 'auto', marginInlineEnd: 0, fontSize: 11 }}
                        >
                          {item.badge}
                        </Tag>
                      )}
                    </button>
                  );
                })}
              </>
            )}
          </aside>

          <section className="qs-content" aria-label={current.label}>
            {current.render()}
          </section>
        </div>
      </App>
    </Modal>
  );
};

export default QuickSettingsModal;
