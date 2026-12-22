import React from 'react';
import { errorText, recovery, type RecoveryAction } from '@/taskPresentation';

type Options = {
  status?: number;
  refresh?: () => void;
  execution?: () => void;
  delivery?: React.ReactNode;
};

const links = {
  quota: ['查看模型额度', '/admin/llm-resource-pool'],
  login: ['重新登录', '/admin/user/login'],
  delivery: ['打开对话核对消息', '/admin/chat'],
  execution: ['查看运行记录', '/admin/diagnostics/timeline'],
  permission: ['查看工作区', '/admin/workspace'],
  diagnostics: ['查看诊断记录', '/admin/diagnostics/overview'],
};

function recoveryAction(action: RecoveryAction, options: Options) {
  if (action === 'delivery' && options.delivery) return options.delivery;
  if (action === 'refresh' || action === 'cli' || (action === 'execution' && options.execution)) {
    const refresh = options.refresh ?? (() => window.location.reload());
    return (
      <button type="button" onClick={action === 'execution' ? options.execution : refresh}
        style={{ color: 'inherit', font: 'inherit', background: 'transparent', border: 0, padding: 0,
          textDecoration: 'underline', cursor: 'pointer' }}>
        {action === 'execution' ? '查看执行记录' : action === 'cli' ? '刷新额度' : options.refresh ? '刷新任务' : '刷新页面'}
      </button>
    );
  }
  const [label, href] = links[action];
  return <a href={href} target="_blank" rel="noopener noreferrer">{label}</a>;
}

// Keep readable messages as strings for existing antd call sites. Never replay a
// failed write, navigate automatically or put a server payload into a link.
export function errorContent(value: unknown, fallback?: string, options: Options = {}) {
  const advice = recovery(value, options.status);
  if (!advice) return errorText(value, fallback);
  return (
    <div style={{ overflowWrap: 'anywhere', whiteSpace: 'normal', textAlign: 'start' }}>
      {advice.explanation}{' '}{recoveryAction(advice.action, options)}
      {advice.code && (
        <details key={advice.code} style={{ fontSize: 12 }}>
          <summary style={{ cursor: 'pointer' }}>查看技术详情</summary>
          <code>{advice.code}</code>
        </details>
      )}
    </div>
  );
}
