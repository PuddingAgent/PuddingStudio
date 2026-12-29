import { fireEvent, render, screen, waitFor } from '@testing-library/react';
import * as React from 'react';
import { getTurnErrorDiagnostic } from '@/services/platform/api';
import ErrorDiagnosticPanel from './ErrorDiagnosticPanel';

jest.mock('@/services/platform/api', () => ({ getTurnErrorDiagnostic: jest.fn() }));
const getDiagnostic = jest.mocked(getTurnErrorDiagnostic);
const copy = jest.fn().mockResolvedValue(undefined);

beforeEach(() => {
  jest.clearAllMocks();
  Object.defineProperty(navigator, 'clipboard', { configurable: true, value: { writeText: copy } });
});

it('loads persisted diagnostics only on expansion and copies the backend report', async () => {
  getDiagnostic.mockResolvedValue({
    errorMessage: 'upload failed',
    diagnostic: { causeTitle: '模型服务连接中断', reportText: '上传请求体：1597297 bytes，Socket 10053', reportJson: '{"errorId":"llm-123"}' },
  });
  render(<ErrorDiagnosticPanel sessionId="session" turnId="turn" errorMessage="upload failed" />);
  expect(getDiagnostic).not.toHaveBeenCalled();
  fireEvent.click(screen.getByText('查看诊断信息'));
  expect(await screen.findByText(/1597297 bytes/)).toBeTruthy();
  expect(getDiagnostic).toHaveBeenCalledWith('session', 'turn');
  fireEvent.click(screen.getByText('复制诊断信息'));
  await screen.findByText('诊断信息已复制');
  expect(copy.mock.calls[0][0]).toContain('Socket 10053');
  expect(copy.mock.calls[0][0]).toContain('"errorId":"llm-123"');
});

it('keeps current facts visible when a stored report cannot be loaded and supports retry', async () => {
  getDiagnostic.mockRejectedValueOnce(new Error('offline')).mockResolvedValueOnce({
    diagnostic: { reportText: 'recovered report' },
  });
  render(<ErrorDiagnosticPanel sessionId="session" turnId="turn" errorMessage="original failure" />);
  fireEvent.click(screen.getByText('查看诊断信息'));
  await screen.findByText(/未能读取完整报告/);
  expect(screen.getByText(/original failure/)).toBeTruthy();
  fireEvent.click(screen.getByText('重新读取'));
  await screen.findByText('recovered report');
});

it('uses live diagnostic facts without refetching and reports clipboard failure honestly', async () => {
  copy.mockRejectedValueOnce(new Error('denied'));
  render(<ErrorDiagnosticPanel sessionId="session" turnId="turn" errorMessage="upload failed"
    event={{ reportText: 'live report', retryable: false }} />);
  fireEvent.click(screen.getByText('查看诊断信息'));
  expect(getDiagnostic).not.toHaveBeenCalled();
  expect(screen.queryByTestId('outbound-diagnostic-summary')).toBeNull();
  fireEvent.click(screen.getByText('复制诊断信息'));
  await waitFor(() => expect(screen.getByText(/复制失败/)).toBeTruthy());
});

it('renders friendly outbound policy details, resolved IPs, and actionable remediation', async () => {
  getDiagnostic.mockResolvedValue({
    errorMessage: '目标地址被本机安全策略拦截',
    diagnostic: {
      causeCode: 'local.outbound_address_blocked',
      causeTitle: '模型服务地址被拦截',
      remediationHint: '请核对服务域名，使用 Ollama 等本机服务时请选择「本机模型」。',
      evidenceJson: JSON.stringify({
        outbound_policy: 'model_api_public',
        outbound_path: 'direct',
        outbound_rule: 'loopback_blocked',
        outbound_resolved_ips: '127.0.0.1,::1',
        outbound_proxy: 'http://127.0.0.1:7897',
      }),
      reportText: '== Pudding 错误报告 ==\noutbound_path=direct\noutbound_rule=loopback_blocked',
      reportJson: '{"CauseCode":"local.outbound_address_blocked"}',
    },
  });

  render(
    <ErrorDiagnosticPanel
      sessionId="session-outbound"
      turnId="turn-outbound"
      errorMessage="目标地址被本机安全策略拦截"
    />,
  );

  fireEvent.click(screen.getByText('查看诊断信息'));

  const summary = await screen.findByTestId('outbound-diagnostic-summary');
  expect(summary.textContent).toContain('出站安全策略拦截详情');
  expect(summary.textContent).toContain('直连');
  expect(summary.textContent).toContain('禁止指向本机回环地址');
  expect(summary.textContent).toContain('公网云服务');
  expect(summary.textContent).toContain('127.0.0.1');
  expect(summary.textContent).toContain('::1');
  expect(summary.textContent).toContain('http://127.0.0.1:7897');

  const remediation = screen.getByTestId('outbound-diagnostic-remediation');
  expect(remediation.textContent).toContain('使用 Ollama 等本机服务时请选择「本机模型」');
  const settingsLink = screen.getByRole('link', { name: '前往服务商设置' });
  expect(settingsLink.getAttribute('href')).toBe('/admin/llm-resource-pool');
  expect(screen.getByText('查看策略技术参数')).toBeTruthy();
});
