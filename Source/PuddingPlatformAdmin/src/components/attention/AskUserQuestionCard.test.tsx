import { fireEvent, render, screen, waitFor } from '@testing-library/react';
import * as React from 'react';
import { answerAgentQuestion } from '@/services/mobileApi';
import AskUserQuestionCard from './AskUserQuestionCard';

jest.mock('@/services/mobileApi', () => ({
  ...jest.requireActual('@/services/mobileApi'),
  answerAgentQuestion: jest.fn(),
}));

const mockedAnswer = answerAgentQuestion as jest.Mock;

describe('AskUserQuestionCard', () => {
  const sampleQuestion = {
    questionId: 'q_001',
    workspaceId: 'default',
    agentId: 'agent_1',
    agentName: '架构助手',
    agentSourceKind: 'cli',
    title: '确认模型池写入策略',
    description: '请确认是否允许 API 模型参与编码阶段。',
    images: [{ url: '/api/files/att_01', caption: '当前配置页面截图' }],
    status: 'pending',
    createdAtUtc: '2026-12-26T10:00:00Z',
    questions: [
      {
        id: 'q1',
        kind: 'single_select' as const,
        prompt: 'API 模型是否允许参与编码阶段？',
        required: true,
        options: [
          { id: 'opt_readonly', label: '仅允许调研与验收' },
          { id: 'opt_both', label: '两者都支持', recommended: true },
        ],
      },
      {
        id: 'q2',
        kind: 'multi_select' as const,
        prompt: '需要开启哪些渠道？',
        options: [
          { id: 'web', label: '网页桌面通知', recommended: true },
          { id: 'app', label: '手机 App 推送' },
        ],
      },
    ],
  };

  beforeEach(() => {
    jest.clearAllMocks();
  });

  it('渲染附图、推荐选项与强制「其他意见」入口并成功提交唤醒', async () => {
    mockedAnswer.mockResolvedValueOnce({
      questionId: 'q_001',
      status: 'answered',
      deliveryState: 'woken',
    });
    const onAnswered = jest.fn();

    render(<AskUserQuestionCard question={sampleQuestion} onAnswered={onAnswered} />);

    expect(screen.getByText('确认模型池写入策略')).toBeTruthy();
    expect(screen.getByTestId('ask-user-question-images')).toBeTruthy();
    expect(screen.getByTestId('ask-option-other-q1')).toBeTruthy();
    expect(screen.getByTestId('ask-option-other-q2')).toBeTruthy();
    expect(screen.getByText('对以上选项均不满意？直接输入我的意见')).toBeTruthy();

    // 选择 q1 的「其他」并填写自定义意见
    fireEvent.click(screen.getByTestId('ask-option-other-q1'));
    fireEvent.change(screen.getByTestId('ask-other-input-q1'), {
      target: { value: '按任务标签动态决定' },
    });

    fireEvent.click(screen.getByTestId('ask-question-submit-btn'));

    await waitFor(() => expect(mockedAnswer).toHaveBeenCalledTimes(1));
    const [qId, payload] = mockedAnswer.mock.calls[0];
    expect(qId).toBe('q_001');
    expect(payload.idempotencyKey).toBeTruthy();
    expect(payload.answers).toEqual([
      { questionId: 'q1', otherText: '按任务标签动态决定', selectedOptionIds: undefined },
      { questionId: 'q2', selectedOptionIds: ['web'], otherText: undefined },
    ]);
    expect(await screen.findByTestId('ask-user-question-resolved')).toBeTruthy();
    expect(onAnswered).toHaveBeenCalledWith('q_001', expect.objectContaining({ deliveryState: 'woken' }));
  });

  it('409 already_resolved 时温和展示已在其他端完成答复', async () => {
    mockedAnswer.mockRejectedValueOnce({
      response: {
        status: 409,
        data: {
          code: 'already_resolved',
          resolvedByClient: 'PuddingMobile',
        },
      },
    });

    render(<AskUserQuestionCard question={sampleQuestion} />);
    fireEvent.click(screen.getByTestId('ask-question-submit-btn'));

    const resolved = await screen.findByTestId('ask-user-question-resolved');
    expect(resolved.textContent).toContain('PuddingMobile');
  });
});
