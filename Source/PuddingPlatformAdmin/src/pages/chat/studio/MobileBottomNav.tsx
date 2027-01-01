import {
  ApartmentOutlined,
  BellOutlined,
  EllipsisOutlined,
  FolderOpenOutlined,
  MessageOutlined,
  OrderedListOutlined,
  PlusOutlined,
  SafetyCertificateOutlined,
  SettingOutlined,
} from '@ant-design/icons';
import { history, useModel } from '@umijs/max';
import {
  Alert,
  Badge,
  Button,
  Card,
  Drawer,
  Empty,
  Flex,
  Space,
  Spin,
  Tag,
  Typography,
} from 'antd';
import React, { useCallback, useEffect, useState } from 'react';
import {
  getAttentionInbox,
  type AttentionInboxDto,
} from '@/services/mobileApi';
import { decideSessionApproval } from '@/services/platform/api';
import { AskUserQuestionCard } from '@/components/attention/AskUserQuestionCard';
import { plainText, systemLabel } from '@/taskPresentation';
import type { Studio } from './StudioContext';

const { Text } = Typography;

export interface MobileBottomNavProps {
  studio: Studio;
}

const MobileBottomNav: React.FC<MobileBottomNavProps> = ({ studio }) => {
  const { initialState } = useModel('@@initialState');
  const [inboxOpen, setInboxOpen] = useState(false);
  const [moreOpen, setMoreOpen] = useState(false);
  const [inboxLoading, setInboxLoading] = useState(false);
  const [inbox, setInbox] = useState<AttentionInboxDto | null>(null);
  const [decidingId, setDecidingId] = useState<string | null>(null);

  const loadInbox = useCallback(async () => {
    if (!studio.workspaceId || process.env.NODE_ENV === 'test') return;
    setInboxLoading(true);
    try {
      const data = await getAttentionInbox({ workspaceId: studio.workspaceId });
      setInbox(data);
    } catch {
      // 忽略网络错误，保留旧快照
    } finally {
      setInboxLoading(false);
    }
  }, [studio.workspaceId]);

  useEffect(() => {
    if (!inboxOpen) return;
    void loadInbox();
  }, [inboxOpen, loadInbox]);

  const pendingCount =
    (inbox?.questions.length ?? 0) +
    (inbox?.approvals.length ?? 0) +
    (inbox?.taskConfirmations.length ?? 0) +
    studio.pending.length;

  const activeKind = studio.tabs.current.page.kind;
  const activeTab = inboxOpen
    ? 'inbox'
    : moreOpen
      ? 'more'
      : activeKind === 'tasks' || activeKind === 'detail' || activeKind === 'task-editor'
        ? 'tasks'
        : 'chat';

  const handleQuickApprove = async (
    sessionId: string | undefined,
    approvalId: string,
    decision: 'allow_once' | 'deny',
  ) => {
    if (!sessionId || decidingId) return;
    setDecidingId(approvalId);
    try {
      await decideSessionApproval(sessionId, { approvalId, decision });
      await loadInbox();
    } finally {
      setDecidingId(null);
    }
  };

  return (
    <>
      <nav
        className="ps-mobile-bottom-nav"
        aria-label="移动端底部导航"
        data-testid="mobile-bottom-nav"
      >
        <button
          type="button"
          className="ps-mobile-nav-item"
          data-active={activeTab === 'inbox'}
          onClick={() => {
            setMoreOpen(false);
            setInboxOpen(true);
          }}
        >
          <Badge count={pendingCount} size="small" offset={[4, -2]}>
            <BellOutlined />
          </Badge>
          <span>待办</span>
        </button>

        <button
          type="button"
          className="ps-mobile-nav-item"
          data-active={activeTab === 'chat'}
          onClick={() => {
            setInboxOpen(false);
            setMoreOpen(false);
            const chatTab = studio.tabs.deck.items.find(
              (item) => item.page.kind === 'chat',
            );
            if (chatTab) {
              studio.tabs.activate(chatTab.page);
            } else {
              studio.newSession();
            }
          }}
        >
          <MessageOutlined />
          <span>对话</span>
        </button>

        <button
          type="button"
          className="ps-mobile-nav-item"
          data-active={activeTab === 'tasks'}
          onClick={() => {
            setInboxOpen(false);
            setMoreOpen(false);
            studio.open('tasks');
          }}
        >
          <OrderedListOutlined />
          <span>任务</span>
        </button>

        <button
          type="button"
          className="ps-mobile-nav-item"
          data-active={activeTab === 'more'}
          onClick={() => {
            setInboxOpen(false);
            setMoreOpen(true);
          }}
        >
          <EllipsisOutlined />
          <span>更多</span>
        </button>
      </nav>

      <Drawer
        title="待我处理"
        placement="bottom"
        height="82dvh"
        open={inboxOpen}
        onClose={() => setInboxOpen(false)}
        extra={
          <Button size="small" onClick={() => void loadInbox()} loading={inboxLoading}>
            刷新
          </Button>
        }
        styles={{
          body: {
            padding: '12px 14px calc(16px + env(safe-area-inset-bottom))',
          },
        }}
      >
        {inboxLoading && !inbox ? (
          <Flex justify="center" style={{ padding: 32 }}>
            <Spin />
          </Flex>
        ) : (
          <Flex vertical gap={12}>
            {(inbox?.questions ?? []).map((q) => (
              <AskUserQuestionCard
                key={q.questionId}
                question={q}
                compact
                onAnswered={() => void loadInbox()}
              />
            ))}

            {(inbox?.approvals ?? []).map((apr) => (
              <Card
                key={apr.approvalId}
                size="small"
                title={
                  <Space size={6} wrap>
                    <Tag color={apr.riskLevel === 'high' ? 'error' : 'orange'}>
                      {systemLabel(apr.toolName, '工具调用')}
                    </Tag>
                    <Text strong>{apr.agentName || '工具审批'}</Text>
                  </Space>
                }
              >
                <Flex vertical gap={10}>
                  <Text>{apr.description}</Text>
                  <Flex justify="end" gap={8}>
                    <Button
                      size="small"
                      danger
                      loading={decidingId === apr.approvalId}
                      disabled={!apr.sessionId || decidingId !== null}
                      onClick={() =>
                        void handleQuickApprove(apr.sessionId, apr.approvalId, 'deny')
                      }
                    >
                      拒绝
                    </Button>
                    <Button
                      size="small"
                      type="primary"
                      loading={decidingId === apr.approvalId}
                      disabled={!apr.sessionId || decidingId !== null}
                      onClick={() =>
                        void handleQuickApprove(
                          apr.sessionId,
                          apr.approvalId,
                          'allow_once',
                        )
                      }
                    >
                      允许一次
                    </Button>
                  </Flex>
                </Flex>
              </Card>
            ))}

            {(inbox?.taskConfirmations ?? []).map((item) => (
              <Alert
                key={item.taskId}
                type="warning"
                showIcon
                message={item.title}
                description={plainText(item.reason, '等待人工阶段确认')}
                action={
                  <Button
                    size="small"
                    type="primary"
                    onClick={() => {
                      setInboxOpen(false);
                      studio.tabs.activate({
                        kind: 'detail',
                        taskId: item.taskId,
                        title: item.title,
                      });
                    }}
                  >
                    去处理
                  </Button>
                }
              />
            ))}

            {!inboxLoading &&
              (inbox?.questions.length ?? 0) === 0 &&
              (inbox?.approvals.length ?? 0) === 0 &&
              (inbox?.taskConfirmations.length ?? 0) === 0 && (
                <Empty
                  image={Empty.PRESENTED_IMAGE_SIMPLE}
                  description="当前无待处理阻塞项，智能体正在自主推进任务"
                />
              )}
          </Flex>
        )}
      </Drawer>

      <Drawer
        title="快捷入口"
        placement="bottom"
        height="auto"
        open={moreOpen}
        onClose={() => setMoreOpen(false)}
        styles={{
          body: {
            padding: '12px 16px calc(20px + env(safe-area-inset-bottom))',
          },
        }}
      >
        <Flex vertical gap={10}>
          <Button
            block
            size="large"
            type="primary"
            icon={<PlusOutlined />}
            onClick={() => {
              setMoreOpen(false);
              studio.open('new');
            }}
          >
            快速新建任务
          </Button>
          <Button
            block
            size="large"
            icon={<FolderOpenOutlined />}
            onClick={() => {
              setMoreOpen(false);
              studio.setFilesOpen(true);
            }}
          >
            文件
          </Button>
          <Button
            block
            size="large"
            icon={<ApartmentOutlined />}
            onClick={() => {
              setMoreOpen(false);
              studio.workflows();
            }}
          >
            工作流编排器
          </Button>
          <Button
            block
            size="large"
            icon={<SafetyCertificateOutlined />}
            onClick={() => {
              setMoreOpen(false);
              history.push('/account/security');
            }}
          >
            账号安全与 SM2 移动设备绑定
          </Button>
          {initialState?.currentUser?.access === 'admin' && (
            <Button
              block
              size="large"
              icon={<SettingOutlined />}
              onClick={() => {
                setMoreOpen(false);
                history.push('/system-config/mobile-devices');
              }}
            >
              移动端与设备治理（管理员）
            </Button>
          )}
        </Flex>
      </Drawer>
    </>
  );
};

export default MobileBottomNav;
