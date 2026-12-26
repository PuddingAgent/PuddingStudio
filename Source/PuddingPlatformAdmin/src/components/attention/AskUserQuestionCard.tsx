import {
  CheckCircleFilled,
  InfoCircleOutlined,
  QuestionCircleOutlined,
  SendOutlined,
} from '@ant-design/icons';
import {
  Alert,
  Button,
  Card,
  Checkbox,
  Collapse,
  Flex,
  Image,
  Input,
  Radio,
  Space,
  Tag,
  Typography,
} from 'antd';
import React, { useMemo, useState } from 'react';
import {
  answerAgentQuestion,
  isAlreadyResolvedConflict,
  type AgentQuestionAnswerEntry,
  type AgentQuestionDto,
  type AgentQuestionItemDto,
  type AgentQuestionOptionDto,
  type AnswerAgentQuestionResponse,
} from '@/services/mobileApi';

const { Text, Paragraph } = Typography;

const OTHER_OPTION_ID = '__pudding_other__';

function sortOptionsRecommendedFirst(
  options: AgentQuestionOptionDto[] = [],
): AgentQuestionOptionDto[] {
  return [...options].sort((a, b) => Number(!!b.recommended) - Number(!!a.recommended));
}

interface QuestionDraft {
  selectedIds: string[];
  otherSelected: boolean;
  otherText: string;
  freeText: string;
}

function createInitialDrafts(
  questions: AgentQuestionItemDto[],
): Record<string, QuestionDraft> {
  const result: Record<string, QuestionDraft> = {};
  for (const q of questions) {
    const recommended = (q.options ?? []).filter((o) => o.recommended).map((o) => o.id);
    const defaultSelected =
      q.kind === 'single_select'
        ? recommended.slice(0, 1)
        : q.kind === 'multi_select'
          ? recommended
          : [];
    result[q.id] = {
      selectedIds: defaultSelected,
      otherSelected: false,
      otherText: '',
      freeText: '',
    };
  }
  return result;
}

export interface AskUserQuestionCardProps {
  question: AgentQuestionDto;
  compact?: boolean;
  onAnswered?: (
    questionId: string,
    result?: AnswerAgentQuestionResponse,
  ) => void;
}

export const AskUserQuestionCard: React.FC<AskUserQuestionCardProps> = ({
  question,
  compact = false,
  onAnswered,
}) => {
  const [drafts, setDrafts] = useState<Record<string, QuestionDraft>>(() =>
    createInitialDrafts(question.questions ?? []),
  );
  const [overrideFeedback, setOverrideFeedback] = useState('');
  const [submitting, setSubmitting] = useState(false);
  const [errorText, setErrorText] = useState('');
  const [answeredInfo, setAnsweredInfo] = useState<{
    deliveryState?: string;
    resolvedByClient?: string;
  } | null>(
    question.status === 'answered'
      ? {
          deliveryState: question.deliveryState,
          resolvedByClient: question.resolvedByClient,
        }
      : null,
  );

  const idempotencyKey = useMemo(
    () => `web_q_${question.questionId}_${Date.now().toString(36)}`,
    [question.questionId],
  );

  const updateDraft = (qId: string, patch: Partial<QuestionDraft>) => {
    setDrafts((prev) => ({
      ...prev,
      [qId]: {
        ...(prev[qId] ?? {
          selectedIds: [],
          otherSelected: false,
          otherText: '',
          freeText: '',
        }),
        ...patch,
      },
    }));
  };

  const validateAndBuildAnswers = (): {
    valid: boolean;
    message?: string;
    answers: AgentQuestionAnswerEntry[];
  } => {
    const trimmedOverride = overrideFeedback.trim();
    const answers: AgentQuestionAnswerEntry[] = [];

    for (const q of question.questions ?? []) {
      const d = drafts[q.id] ?? {
        selectedIds: [],
        otherSelected: false,
        otherText: '',
        freeText: '',
      };

      if (q.kind === 'free_text') {
        const text = d.freeText.trim();
        if (q.required && !text && !trimmedOverride) {
          return {
            valid: false,
            message: `请填写「${q.prompt}」或在下方的直接意见中回复`,
            answers: [],
          };
        }
        answers.push({
          questionId: q.id,
          freeText: text || undefined,
        });
      } else {
        const selectedOptionIds = d.selectedIds.filter(
          (id) => id !== OTHER_OPTION_ID,
        );
        const otherText = d.otherSelected ? d.otherText.trim() : '';

        if (d.otherSelected && !otherText && !trimmedOverride) {
          return {
            valid: false,
            message: `已选择「其他意见」，请为「${q.prompt}」输入具体内容`,
            answers: [],
          };
        }

        if (
          q.required !== false &&
          selectedOptionIds.length === 0 &&
          !otherText &&
          !trimmedOverride
        ) {
          return {
            valid: false,
            message: `请回答「${q.prompt}」，或在底部输入自定义意见`,
            answers: [],
          };
        }

        answers.push({
          questionId: q.id,
          selectedOptionIds: selectedOptionIds.length ? selectedOptionIds : undefined,
          otherText: otherText || undefined,
        });
      }
    }

    return { valid: true, answers };
  };

  const handleSubmit = async () => {
    if (submitting || answeredInfo) return;
    const checked = validateAndBuildAnswers();
    if (!checked.valid) {
      setErrorText(checked.message || '请完成必填问题');
      return;
    }

    setSubmitting(true);
    setErrorText('');
    try {
      const res = await answerAgentQuestion(question.questionId, {
        idempotencyKey,
        answers: checked.answers,
        overrideFeedback: overrideFeedback.trim() || undefined,
      });
      setAnsweredInfo({
        deliveryState: res.deliveryState ?? 'woken',
      });
      onAnswered?.(question.questionId, res);
    } catch (error) {
      const conflict = isAlreadyResolvedConflict(error);
      if (conflict.resolved) {
        setAnsweredInfo({
          resolvedByClient: conflict.resolvedByClient || '其他客户端',
        });
        onAnswered?.(question.questionId);
      } else {
        setErrorText('提交答复失败，请检查网络后重试。');
      }
    } finally {
      setSubmitting(false);
    }
  };

  const isResolved = Boolean(answeredInfo) || question.status !== 'pending';

  return (
    <Card
      size={compact ? 'small' : 'default'}
      data-testid="ask-user-question-card"
      data-question-id={question.questionId}
      style={{
        borderLeft: '3px solid #1677ff',
        marginBottom: compact ? 8 : 12,
      }}
      title={
        <Space wrap size={8}>
          <QuestionCircleOutlined style={{ color: '#1677ff' }} />
          <Text strong>{question.title}</Text>
          {question.agentName && (
            <Tag color="blue">{question.agentName}</Tag>
          )}
          {question.agentSourceKind && (
            <Tag>{question.agentSourceKind.toUpperCase()}</Tag>
          )}
        </Space>
      }
      extra={
        isResolved ? (
          <Tag color="success" icon={<CheckCircleFilled />}>
            已答复
          </Tag>
        ) : (
          <Tag color="processing">等待你的回复</Tag>
        )
      }
    >
      <Flex vertical gap={12}>
        {question.description && (
          <Paragraph style={{ marginBottom: 0, whiteSpace: 'pre-wrap' }}>
            {question.description}
          </Paragraph>
        )}

        {question.images && question.images.length > 0 && (
          <Image.PreviewGroup>
            <Flex wrap gap={10} data-testid="ask-user-question-images">
              {question.images.map((img, idx) => (
                <Flex
                  key={`${img.url}_${idx}`}
                  vertical
                  gap={4}
                  style={{ maxWidth: 180 }}
                >
                  <Image
                    src={img.url}
                    alt={img.caption || `附图 ${idx + 1}`}
                    width={160}
                    height={104}
                    style={{ objectFit: 'cover', borderRadius: 6 }}
                  />
                  {img.caption && (
                    <Text type="secondary" style={{ fontSize: 12 }}>
                      {img.caption}
                    </Text>
                  )}
                </Flex>
              ))}
            </Flex>
          </Image.PreviewGroup>
        )}

        {isResolved ? (
          <Alert
            type="success"
            showIcon
            icon={<InfoCircleOutlined />}
            data-testid="ask-user-question-resolved"
            message={
              answeredInfo?.resolvedByClient
                ? `该问题已在 ${answeredInfo.resolvedByClient} 完成答复`
                : answeredInfo?.deliveryState === 'queued'
                  ? '答复已提交：目标智能体正忙，已加入排队队列，待当前轮结束后自动处理。'
                  : '答复已提交：已唤醒智能体开始新一轮处理。'
            }
          />
        ) : (
          <>
            {(question.questions ?? []).map((q, index) => {
              const draft = drafts[q.id] ?? {
                selectedIds: [],
                otherSelected: false,
                otherText: '',
                freeText: '',
              };
              const sortedOptions = sortOptionsRecommendedFirst(q.options);

              return (
                <div
                  key={q.id}
                  data-testid={`ask-question-item-${q.id}`}
                  style={{
                    padding: '10px 12px',
                    borderRadius: 8,
                    background: 'rgba(125, 125, 125, 0.05)',
                  }}
                >
                  <Flex align="center" gap={6} style={{ marginBottom: 8 }}>
                    <Text strong>
                      {index + 1}. {q.prompt}
                    </Text>
                    {q.required !== false && q.kind !== 'free_text' && (
                      <Text type="danger">*</Text>
                    )}
                    <Tag style={{ marginLeft: 'auto' }}>
                      {q.kind === 'single_select'
                        ? '单选'
                        : q.kind === 'multi_select'
                          ? '多选'
                          : '简答'}
                    </Tag>
                  </Flex>

                  {q.kind === 'single_select' && (
                    <Radio.Group
                      value={
                        draft.otherSelected
                          ? OTHER_OPTION_ID
                          : draft.selectedIds[0]
                      }
                      onChange={(e) => {
                        const val = e.target.value as string;
                        if (val === OTHER_OPTION_ID) {
                          updateDraft(q.id, {
                            selectedIds: [],
                            otherSelected: true,
                          });
                        } else {
                          updateDraft(q.id, {
                            selectedIds: [val],
                            otherSelected: false,
                          });
                        }
                      }}
                      style={{ width: '100%' }}
                    >
                      <Flex vertical gap={6}>
                        {sortedOptions.map((opt) => (
                          <Radio
                            key={opt.id}
                            value={opt.id}
                            data-testid={`ask-option-${q.id}-${opt.id}`}
                          >
                            <Space size={6} wrap>
                              <span>{opt.label}</span>
                              {opt.recommended && (
                                <Tag color="green" style={{ margin: 0 }}>
                                  推荐
                                </Tag>
                              )}
                            </Space>
                            {opt.description && (
                              <div style={{ fontSize: 12, opacity: 0.7 }}>
                                {opt.description}
                              </div>
                            )}
                          </Radio>
                        ))}
                        {/* 规范硬约束：强制提供「其他（自定义意见）」 */}
                        <Radio
                          value={OTHER_OPTION_ID}
                          data-testid={`ask-option-other-${q.id}`}
                        >
                          其他（输入自定义意见）
                        </Radio>
                      </Flex>
                    </Radio.Group>
                  )}

                  {q.kind === 'multi_select' && (
                    <Flex vertical gap={6}>
                      <Checkbox.Group
                        value={draft.selectedIds}
                        onChange={(vals) =>
                          updateDraft(q.id, { selectedIds: vals as string[] })
                        }
                      >
                        <Flex vertical gap={6}>
                          {sortedOptions.map((opt) => (
                            <Checkbox
                              key={opt.id}
                              value={opt.id}
                              data-testid={`ask-option-${q.id}-${opt.id}`}
                            >
                              <Space size={6} wrap>
                                <span>{opt.label}</span>
                                {opt.recommended && (
                                  <Tag color="green" style={{ margin: 0 }}>
                                    推荐
                                  </Tag>
                                )}
                              </Space>
                            </Checkbox>
                          ))}
                        </Flex>
                      </Checkbox.Group>
                      {/* 规范硬约束：多选同样强制支持「其他（自定义意见）」 */}
                      <Checkbox
                        checked={draft.otherSelected}
                        onChange={(e) =>
                          updateDraft(q.id, { otherSelected: e.target.checked })
                        }
                        data-testid={`ask-option-other-${q.id}`}
                      >
                        其他（补充自定义意见）
                      </Checkbox>
                    </Flex>
                  )}

                  {q.kind !== 'free_text' && draft.otherSelected && (
                    <Input
                      style={{ marginTop: 8 }}
                      placeholder="请输入你的自定义意见…"
                      value={draft.otherText}
                      onChange={(e) =>
                        updateDraft(q.id, { otherText: e.target.value })
                      }
                      data-testid={`ask-other-input-${q.id}`}
                    />
                  )}

                  {q.kind === 'free_text' && (
                    <Input.TextArea
                      rows={2}
                      placeholder={q.placeholder || '请输入你的回复（可留空）'}
                      value={draft.freeText}
                      onChange={(e) =>
                        updateDraft(q.id, { freeText: e.target.value })
                      }
                      data-testid={`ask-free-text-${q.id}`}
                    />
                  )}
                </div>
              );
            })}

            {/* 规范硬约束：整张问题单底部强制提供直接兜底意见入口 */}
            <Collapse
              ghost
              size="small"
              items={[
                {
                  key: 'override',
                  label: '对以上选项均不满意？直接输入我的意见',
                  children: (
                    <Input.TextArea
                      rows={2}
                      placeholder="直接写下你的决策、要求或修改方向，将完整发给智能体…"
                      value={overrideFeedback}
                      onChange={(e) => setOverrideFeedback(e.target.value)}
                      data-testid="ask-override-feedback"
                    />
                  ),
                },
              ]}
            />

            {errorText && (
              <Alert type="error" showIcon message={errorText} />
            )}

            <Flex justify="end">
              <Button
                type="primary"
                icon={<SendOutlined />}
                loading={submitting}
                onClick={() => void handleSubmit()}
                data-testid="ask-question-submit-btn"
              >
                提交答复并唤醒智能体
              </Button>
            </Flex>
          </>
        )}
      </Flex>
    </Card>
  );
};

export default AskUserQuestionCard;
