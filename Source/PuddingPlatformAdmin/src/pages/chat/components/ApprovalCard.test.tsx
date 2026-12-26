import { fireEvent, render, screen, waitFor } from '@testing-library/react';
import * as React from 'react';
import ApprovalCard from './ApprovalCard';

describe('ApprovalCard', () => {
  const baseProps = {
    approvalId: 'approval-1',
    toolName: 'shell',
    description: '执行命令 rm -rf /tmp/build',
    riskLevel: 'high' as const,
    status: 'pending' as const,
    requestedAt: '2026-08-12T00:00:00.000Z',
  };

  it('shows scope and rollback before a single closed original request', () => {
    const args = { command: 'pwsh ./update.ps1', cwd: 'D:\\demo', extra: '仅原始参数' };
    const { container } = render(<ApprovalCard {...baseProps} description="更新说明" arguments={args} />);
    expect(Array.from(container.querySelectorAll('dt'), el => el.textContent))
      .toEqual(['要做什么', '涉及文件或命令', '能否回滚']);
    const visible = container.querySelector('dl')!.textContent;
    expect(visible).toContain('执行命令');
    expect(visible).toContain(args.command);
    expect(visible).toContain(args.cwd);
    expect(visible).toContain('无法确认');
    expect(visible).not.toContain(args.extra);
    const details = screen.getByText('查看原始请求').closest('details')!;
    expect(details.open).toBe(false);
    expect(container.querySelectorAll('details')).toHaveLength(1);
    expect(JSON.parse(details.querySelector('pre')!.textContent!)).toEqual({
      toolName: 'shell', description: '更新说明', arguments: args,
    });
    fireEvent.click(details.querySelector('summary')!);
    expect(details.open).toBe(true);
  });

  it('keeps JSON and unknown tool names inside the disclosure without implying undo', () => {
    const { container } = render(<ApprovalCard {...baseProps} toolName="new_unknown_tool"
      description='{"command":"do not expose"}' readOnly />);
    expect(container.querySelector('dl')!.textContent).not.toMatch(/do not expose|new_unknown_tool/);
    expect(screen.getByText(/未提供文件或命令/)).toBeTruthy();
    expect(screen.queryByTestId('approval-card-actions')).toBeNull();
  });

  it('limits one-time CLI requests to allow once or deny', () => {
    render(<ApprovalCard {...baseProps} onceOnly />);
    expect(screen.queryByTestId('approval-card-always-allow')).toBeNull();
    expect(screen.getByTestId('approval-card-allow-once')).toBeTruthy();
    expect(screen.getByTestId('approval-card-deny')).toBeTruthy();
  });

  it('offers only supported CLI leases without enabling permanent approval', async () => {
    const onDecide = jest.fn().mockResolvedValue(undefined);
    render(<ApprovalCard {...baseProps} onceOnly leaseAllowed onDecide={onDecide} />);
    expect(screen.queryByTestId('approval-card-always-allow')).toBeNull();
    fireEvent.click(screen.getByTestId('approval-card-lease-dropdown'));
    const timed = await screen.findByText(/允许 15 分钟/);
    expect(screen.queryByText('本任务期间均允许')).toBeNull();
    fireEvent.click(timed);
    await waitFor(() => expect(onDecide).toHaveBeenCalledWith('approve_lease', undefined,
      expect.objectContaining({ leaseMinutes: 15, leaseScope: 'agent_workspace_tool' })));
  });

  it('renders pending card with tool, description, risk tag and three actions', () => {
    render(<ApprovalCard {...baseProps} />);

    expect(screen.getByTestId('approval-card')).toBeTruthy();
    expect(screen.getByTestId('approval-card-tool').textContent).toContain(
      'shell',
    );
    expect(
      screen.getByTestId('approval-card-description').textContent,
    ).toContain('rm -rf');
    expect(screen.getByTestId('approval-card-risk').textContent).toContain(
      '高风险',
    );
    expect(screen.getByTestId('approval-card-allow-once')).toBeTruthy();
    expect(screen.getByTestId('approval-card-always-allow')).toBeTruthy();
    expect(screen.getByTestId('approval-card-deny')).toBeTruthy();
  });

  it('calls onDecide with allow_once when 允许一次 is clicked', async () => {
    const onDecide = jest.fn().mockResolvedValue(undefined);
    render(<ApprovalCard {...baseProps} onDecide={onDecide} />);

    fireEvent.click(screen.getByTestId('approval-card-allow-once'));
    await waitFor(() =>
      expect(onDecide).toHaveBeenCalledWith('allow_once', undefined),
    );
  });

  it('calls onDecide with deny and the entered reason', async () => {
    const onDecide = jest.fn().mockResolvedValue(undefined);
    render(<ApprovalCard {...baseProps} onDecide={onDecide} />);

    fireEvent.change(screen.getByTestId('approval-card-reason-input'), {
      target: { value: '暂不批准该命令' },
    });
    fireEvent.click(screen.getByTestId('approval-card-deny'));
    await waitFor(() =>
      expect(onDecide).toHaveBeenCalledWith('deny', '暂不批准该命令'),
    );
  });

  it('shows read-only decision for approved cards and hides actions', () => {
    render(
      <ApprovalCard
        {...baseProps}
        status="approved"
        decision="always_allow"
        reason="该工具安全"
      />,
    );

    expect(screen.getByTestId('approval-card-status').textContent).toContain(
      '已批准',
    );
    expect(screen.getByTestId('approval-card-decision-tag').textContent).toContain(
      '始终允许',
    );
    expect(
      screen.getByTestId('approval-card-decision-reason').textContent,
    ).toContain('该工具安全');
    expect(screen.queryByTestId('approval-card-actions')).toBeNull();
  });

  it('shows 审批已过期 for an expired pending card and disables actions', () => {
    render(
      <ApprovalCard
        {...baseProps}
        expiresAt="2000-01-01T00:00:00.000Z"
      />,
    );

    expect(screen.getByTestId('approval-card-expired').textContent).toContain(
      '审批已过期',
    );
    expect(screen.queryByTestId('approval-card-actions')).toBeNull();
  });

  it('支持勾选建议加入自动审批规则并透传扩展字段', async () => {
    const onDecide = jest.fn().mockResolvedValue(undefined);
    render(<ApprovalCard {...baseProps} onDecide={onDecide} />);

    fireEvent.change(screen.getByTestId('approval-card-reason-input'), {
      target: { value: '允许本次并沉淀规则' },
    });
    fireEvent.click(screen.getByTestId('approval-card-suggest-auto-rule'));
    fireEvent.click(screen.getByTestId('approval-card-allow-once'));

    await waitFor(() =>
      expect(onDecide).toHaveBeenCalledWith(
        'allow_once',
        '允许本次并沉淀规则',
        expect.objectContaining({
          suggestAutoRule: true,
          comment: '允许本次并沉淀规则',
          idempotencyKey: expect.any(String),
        }),
      ),
    );
  });

  it('遇到 409 already_resolved 时温和展示已被他端处理', async () => {
    const onDecide = jest.fn().mockRejectedValue({
      response: {
        status: 409,
        data: { code: 'already_resolved', resolvedByClient: 'PuddingMobile' },
      },
    });
    render(<ApprovalCard {...baseProps} onDecide={onDecide} />);

    fireEvent.click(screen.getByTestId('approval-card-allow-once'));
    const resolved = await screen.findByTestId('approval-card-already-resolved');
    expect(resolved.textContent).toContain('PuddingMobile');
  });
});
