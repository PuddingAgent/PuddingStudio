import React from 'react';
import { getTurnErrorDiagnostic } from '@/services/platform/api';
import {
  buildChatDiagnosticCopyPayload,
  extractOutboundDiagnosticDetail,
  formatChatErrorDiagnostic,
  normalizeChatErrorDiagnostic,
  type ChatErrorDiagnosticEvent,
} from '../utils/chatDiagnostics';

const actionStyle: React.CSSProperties = {
  border: 0, background: 'transparent', color: 'var(--pudding-chat-text-secondary, #52617a)',
  padding: '2px 0', font: 'inherit', cursor: 'pointer',
};

const outboundCardStyle: React.CSSProperties = {
  marginTop: 8,
  padding: '12px 14px',
  borderRadius: 8,
  border: '1px solid var(--pudding-chat-border, #dce1eb)',
  background: 'var(--pudding-chat-surface, #fff)',
  color: 'var(--pudding-chat-text, #1f2937)',
  lineHeight: 1.6,
};

const outboundGridStyle: React.CSSProperties = {
  display: 'grid',
  gridTemplateColumns: '76px minmax(0, 1fr)',
  gap: '6px 12px',
  margin: '8px 0 0',
};

const outboundLabelStyle: React.CSSProperties = {
  color: 'var(--pudding-chat-text-muted, #52617a)',
  margin: 0,
};

const outboundValueStyle: React.CSSProperties = {
  margin: 0,
  overflowWrap: 'anywhere',
};

const outboundCodeStyle: React.CSSProperties = {
  display: 'inline-block',
  padding: '0 6px',
  marginRight: 6,
  borderRadius: 4,
  background: 'var(--pudding-chat-surface-muted, #f3f6fb)',
  fontFamily: 'ui-monospace, SFMono-Regular, Menlo, Consolas, monospace',
  fontSize: 11,
};

const remediationBoxStyle: React.CSSProperties = {
  marginTop: 10,
  padding: '8px 10px',
  borderRadius: 6,
  background: 'var(--pudding-chat-accent-soft, #f5f8ff)',
  color: 'var(--pudding-chat-text, #1f2937)',
};

/** Failure details are fetched only when expanded, including after a page reload. */
export default function ErrorDiagnosticPanel({
  event, sessionId, turnId, errorMessage,
}: {
  event?: ChatErrorDiagnosticEvent;
  sessionId?: string | null;
  turnId?: string;
  errorMessage: string;
}) {
  const [open, setOpen] = React.useState(false);
  const [loaded, setLoaded] = React.useState<ChatErrorDiagnosticEvent>();
  const [loading, setLoading] = React.useState(false);
  const [loadError, setLoadError] = React.useState(false);
  const [attempt, setAttempt] = React.useState(0);
  const [copyStatus, setCopyStatus] = React.useState('');
  const diagnostic = normalizeChatErrorDiagnostic(loaded ?? event ?? { errorMessage });
  const hasReport = typeof diagnostic.reportText === 'string' || typeof diagnostic.reportJson === 'string';

  React.useEffect(() => {
    if (!open || hasReport || !sessionId || !turnId) return;
    let active = true;
    setLoading(true);
    setLoadError(false);
    getTurnErrorDiagnostic(sessionId, turnId)
      .then((value) => { if (active) setLoaded(value); })
      .catch(() => { if (active) setLoadError(true); })
      .finally(() => { if (active) setLoading(false); });
    return () => { active = false; };
  }, [open, hasReport, sessionId, turnId, attempt]);

  const copy = async () => {
    const payload = buildChatDiagnosticCopyPayload({ event: diagnostic, sessionId, turnId, errorMessage });
    try {
      await navigator.clipboard.writeText(`${payload.text}\n\n-- JSON --\n${payload.json}`);
      setCopyStatus('诊断信息已复制');
    } catch {
      setCopyStatus('复制失败，请选择下方诊断文本手动复制');
    }
  };
  const text = typeof diagnostic.reportText === 'string'
    ? diagnostic.reportText
    : formatChatErrorDiagnostic(diagnostic, { sessionId, turnId });
  const outboundDetail = extractOutboundDiagnosticDetail(diagnostic);
  return (
    <div data-testid="error-diagnostic-panel" style={{ marginTop: 8, fontSize: 12 }}>
      <div style={{ display: 'flex', alignItems: 'center', gap: 16, flexWrap: 'wrap' }}>
        <button type="button" style={actionStyle} aria-expanded={open} onClick={() => setOpen(!open)}>
          {open ? '收起诊断信息' : '查看诊断信息'}
        </button>
        {open && (
          <button type="button" style={{ ...actionStyle, opacity: loading ? 0.5 : 1 }}
            disabled={loading} onClick={() => void copy()}>复制诊断信息</button>
        )}
        {open && copyStatus && <span role="status">{copyStatus}</span>}
      </div>
      {open && (
        <div>
          {loading && <p role="status">正在读取诊断信息…</p>}
          {loadError && (
            <p role="status">
              未能读取完整报告，以下是当前可用信息。
              <button type="button" style={{ ...actionStyle, marginLeft: 8 }}
                onClick={() => setAttempt(attempt + 1)}>重新读取</button>
            </p>
          )}
          {outboundDetail && (
            <div data-testid="outbound-diagnostic-summary" style={outboundCardStyle}>
              <div style={{ fontWeight: 600 }}>出站安全策略拦截详情</div>
              <dl style={outboundGridStyle}>
                {outboundDetail.pathLabel && (
                  <>
                    <dt style={outboundLabelStyle}>出站路径</dt>
                    <dd style={outboundValueStyle}>{outboundDetail.pathLabel}</dd>
                  </>
                )}
                {outboundDetail.ruleLabel && (
                  <>
                    <dt style={outboundLabelStyle}>拦截规则</dt>
                    <dd style={outboundValueStyle}>{outboundDetail.ruleLabel}</dd>
                  </>
                )}
                {outboundDetail.policyLabel && (
                  <>
                    <dt style={outboundLabelStyle}>适用策略</dt>
                    <dd style={outboundValueStyle}>{outboundDetail.policyLabel}</dd>
                  </>
                )}
                {outboundDetail.resolvedIps.length > 0 && (
                  <>
                    <dt style={outboundLabelStyle}>解析地址</dt>
                    <dd style={outboundValueStyle}>
                      {outboundDetail.resolvedIps.map((ip) => (
                        <code key={ip} style={outboundCodeStyle}>{ip}</code>
                      ))}
                    </dd>
                  </>
                )}
                {outboundDetail.proxyEndpoint && (
                  <>
                    <dt style={outboundLabelStyle}>代理端点</dt>
                    <dd style={outboundValueStyle}>
                      <code style={outboundCodeStyle}>{outboundDetail.proxyEndpoint}</code>
                    </dd>
                  </>
                )}
              </dl>
              <div data-testid="outbound-diagnostic-remediation" style={remediationBoxStyle}>
                <strong>修复建议：</strong>
                <span>{outboundDetail.remediationHint}</span>
                {outboundDetail.actionLink && (
                  <a
                    href={outboundDetail.actionLink.href}
                    target="_blank"
                    rel="noopener noreferrer"
                    style={{ marginLeft: 8, textDecoration: 'underline', fontWeight: 500 }}
                  >
                    {outboundDetail.actionLink.label}
                  </a>
                )}
              </div>
              {(outboundDetail.pathCode || outboundDetail.ruleCode || outboundDetail.policyCode) && (
                <details style={{ marginTop: 8 }}>
                  <summary style={{ cursor: 'pointer', color: 'var(--pudding-chat-text-secondary, #52617a)' }}>
                    查看策略技术参数
                  </summary>
                  <div style={{ marginTop: 6, fontFamily: 'ui-monospace, SFMono-Regular, Menlo, Consolas, monospace', fontSize: 11 }}>
                    {outboundDetail.policyCode && <div>outbound_policy: {outboundDetail.policyCode}</div>}
                    {outboundDetail.pathCode && <div>outbound_path: {outboundDetail.pathCode}</div>}
                    {outboundDetail.ruleCode && <div>outbound_rule: {outboundDetail.ruleCode}</div>}
                    {outboundDetail.resolvedIps.length > 0 && (
                      <div>outbound_resolved_ips: {outboundDetail.resolvedIps.join(', ')}</div>
                    )}
                    {outboundDetail.proxyEndpoint && <div>outbound_proxy: {outboundDetail.proxyEndpoint}</div>}
                  </div>
                </details>
              )}
            </div>
          )}
          <pre style={{
            whiteSpace: 'pre-wrap', overflowWrap: 'anywhere', maxHeight: 360, overflow: 'auto',
            margin: '8px 0 0', padding: '12px 14px', lineHeight: 1.65, borderRadius: 8,
            border: '1px solid var(--pudding-chat-border, #dce1eb)',
            background: 'var(--pudding-chat-surface, #fff)', color: 'inherit',
          }}>
            {text}
          </pre>
        </div>
      )}
    </div>
  );
}
