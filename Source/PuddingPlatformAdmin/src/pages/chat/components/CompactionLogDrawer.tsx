import { EmptyState, ErrorAlert, Skeleton } from '@/components/FeedbackStates';
import { ResponsiveDrawer } from '@/components/ResponsiveOverlay';
import { useViewportMode } from '@/hooks/useViewportMode';
import { getCompactionSnapshot } from '@/services/domains/sessions/compactionSnapshot';
import type {
  CompactionSnapshotStage,
  SnapshotMessage,
  SnapshotTool,
} from '@/services/domains/sessions/compactionSnapshot';
import { NODE_STATUS_LABELS } from '@/services/platform/taskStatus';
import { Alert, Button, Pagination, Tabs } from 'antd';
import React, { useEffect, useState } from 'react';
import { formatCompactionFailure } from '../utils/compactionFailure';
import './CompactionLogDrawer.less';

type Stage = CompactionSnapshotStage;
type Detail = Stage['detail'];

const roleNames: Record<string, string> = {
  system: '系统',
  user: '用户',
  assistant: '助手',
  tool: '工具',
};

const pageSize = 20;
const previewSize = 16_000;

// Raw text only. Neither Markdown renderers nor external resources belong in a snapshot.
function Verbatim({ text }: { text: string }) {
  const [full, setFull] = useState(false);
  return (
    <>
      <pre>{full ? text : text.slice(0, previewSize)}</pre>
      {text.length > previewSize && (
        <Button size="small" onClick={() => setFull(!full)}>
          {full ? '收起长文本' : '展开完整原文'}
        </Button>
      )}
    </>
  );
}

function TechnicalDetail({ title, value }: { title: string; value: unknown }) {
  const [open, setOpen] = useState(false);
  return (
    <details onToggle={(event) => setOpen(event.currentTarget.open)}>
      <summary>{title}</summary>
      {open && <Verbatim text={JSON.stringify(value, null, 2)} />}
    </details>
  );
}

function Messages({ messages }: { messages: SnapshotMessage[] }) {
  const [page, setPage] = useState(1);
  const first = (page - 1) * pageSize;
  return (
    <>
      <div className="snapshot-count">
        {messages.length} 条消息
        {messages.length > pageSize && (
          <Pagination
            simple={{ readOnly: true }}
            size="small"
            current={page}
            total={messages.length}
            pageSize={pageSize}
            showSizeChanger={false}
            onChange={setPage}
          />
        )}
      </div>
      {messages.slice(first, first + pageSize).map((message, index) => {
        const number = first + index + 1;
        const role = message.providerRole || message.role;
        return (
          <article key={number}>
            <strong>
              {number} · {roleNames[role.toLowerCase()] ?? role}
            </strong>
            {message.isContextSummary && ' · 上下文摘要'}
            {message.sequence != null && ' · 原序号 ' + message.sequence}
            {message.content && <Verbatim text={message.content} />}
            {(message.toolName || message.toolCallId) && (
              <details>
                <summary>工具与调用编号</summary>
                {message.toolName} {message.toolCallId}
              </details>
            )}
            {!!message.toolCalls?.length && (
              <TechnicalDetail title="工具调用" value={message.toolCalls} />
            )}
            {!!message.contentParts?.length && (
              <TechnicalDetail
                title="消息内容分段"
                value={message.contentParts}
              />
            )}
          </article>
        );
      })}
    </>
  );
}

function toolName(tool: string | SnapshotTool) {
  return typeof tool === 'string' ? tool : tool.name;
}

function ToolChanges({
  from,
  to,
  title,
}: {
  from?: Detail;
  to?: Detail;
  title: string;
}) {
  if (!from?.tools || !to?.tools) return null;
  const before = new Set(from.tools.map(toolName));
  const after = new Set(to.tools.map(toolName));
  const added = [...after].filter((name) => !before.has(name));
  const removed = [...before].filter((name) => !after.has(name));
  return (
    <div>
      <strong>{title}</strong>
      {added.length + removed.length === 0 ? (
        ' · 清单未变'
      ) : (
        <>
          {!!added.length && <div>新增 · {added.join('、')}</div>}
          {!!removed.length && <div>移除 · {removed.join('、')}</div>}
        </>
      )}
    </div>
  );
}

function Comparison({
  stages,
  sessionId,
  compactionId,
  refresh,
}: {
  stages: Stage[];
  sessionId: string;
  compactionId: string;
  refresh: () => void;
}) {
  const wide = useViewportMode() === 'desktop';
  const latest = (kind: string) =>
    stages.findLast((s) => s.kind === kind)?.detail;
  const start = latest('started');
  const source = latest('summary_input');
  const generated = latest('generated');
  const applying = latest('applying');
  const outcome = latest('outcome');
  const handoff = latest('handoff');
  const input = latest('first_input');
  const next = input?.nextSessionId || handoff?.nextSessionId;
  const failure =
    latest('handoff_failed') ??
    latest('request_failed') ??
    latest('interrupted');
  const before = outcome?.beforeTokens ?? start?.initialUsedTokens;
  const after = outcome?.afterTokens;
  const status =
    failure || outcome?.outcome === 'Failed'
      ? NODE_STATUS_LABELS.failed
      : outcome?.applied
        ? NODE_STATUS_LABELS.completed
        : outcome?.applied === false
          ? '未写入'
          : '尚无结果';
  const explanation =
    formatCompactionFailure({
      reason: failure?.reason ?? outcome?.reason,
    })?.split('\n')[0] ??
    (failure?.phase === 'session_handoff'
      ? '未能切换到新会话，请检查实际写入的摘要。'
      : failure?.phase === 'publish_result'
        ? '整理结果未能发布，请核对已写入的摘要和后续会话。'
        : failure?.phase === 'resolve_profile'
          ? '未能读取智能体配置，请检查配置后重试。'
          : failure || outcome?.outcome === 'Failed'
            ? '本次整理未完成，请展开技术详情查看原因。'
            : undefined);
  const missing = (kind: string, hint: string) => (
    <EmptyState
      action={
        <Button size="small" onClick={refresh}>
          重新读取
        </Button>
      }
    >
      {stages.some(
        (s) => s.kind === 'capture_limit' && s.detail.omittedKind === kind,
      )
        ? '快照达到大小上限，这部分内容未保存。'
        : hint}
    </EmptyState>
  );

  const panes = [
    {
      key: 'source',
      label: '压缩前',
      children: (
        <>
          {source?.agentWorkSummary && (
            <Verbatim text={source.agentWorkSummary} />
          )}
          {source?.preCompactionFacts && (
            <TechnicalDetail
              title="整理前的补充信息"
              value={source.preCompactionFacts}
            />
          )}
          {source?.messages?.length ? (
            <Messages messages={source.messages} />
          ) : (
            missing(
              'summary_input',
              '未记录送去压缩的消息，可能在准备阶段已停止。',
            )
          )}
        </>
      ),
    },
    {
      key: 'output',
      label: '压缩输出',
      children: (
        <>
          <strong>生成的摘要</strong>
          {generated?.summaryFallbackUsed && ' · 使用本地提取结果'}
          {generated?.summary ? (
            <Verbatim text={generated.summary} />
          ) : (
            missing('generated', '暂无候选摘要，生成可能尚未完成。')
          )}
          <strong>实际写入的摘要</strong>
          {outcome?.applied && outcome.summaryMarkdown ? (
            <Verbatim text={outcome.summaryMarkdown} />
          ) : (
            missing(
              'outcome',
              outcome?.applied === false
                ? '本次没有替换上下文。'
                : '尚未记录写入的摘要。',
            )
          )}
          {applying?.tools && (
            <details>
              <summary>写入时的工具清单（{applying.tools.length}）</summary>
              <p>{applying.tools.map(toolName).join('、')}</p>
            </details>
          )}
          <ToolChanges from={start} to={applying} title="准备到写入" />
        </>
      ),
    },
    {
      key: 'input',
      label: '首次输入',
      children: input ? (
        <>
          {input.modelId && <div>模型 · {input.modelId}</div>}
          <ToolChanges from={applying} to={input} title="写入到首次输入" />
          {input.tools && (
            <details>
              <summary>工具定义（{input.tools.length}）</summary>
              {input.tools.map((tool, index) => (
                <TechnicalDetail
                  key={index}
                  title={toolName(tool)}
                  value={tool}
                />
              ))}
            </details>
          )}
          <Messages messages={input.messages ?? []} />
        </>
      ) : (
        missing(
          'first_input',
          failure || outcome?.applied === false
            ? '未记录后续请求，请查看整理结果。'
            : '尚未记录整理后的首次模型请求。继续对话后可重新读取。',
        )
      ),
    },
  ];

  return (
    <div className="compaction-snapshot">
      <div className="snapshot-overview">
        <strong>整理{status}</strong>
        {before != null && <span>压缩前 {before.toLocaleString()} Token</span>}
        {after != null && <span>压缩后 {after.toLocaleString()} Token</span>}
        {outcome?.durationMs != null && (
          <span>耗时 {outcome.durationMs.toLocaleString()} 毫秒</span>
        )}
      </div>
      {explanation && <div>{explanation}</div>}
      <div>
        原会话 · {sessionId}
        {next &&
          (next === sessionId ? '（在本会话继续）' : ' → 后续会话 · ' + next)}
      </div>
      <TechnicalDetail
        title="记录与技术详情"
        value={{
          compactionId,
          stages: stages.map(({ kind, atUtc, detail }) => {
            const {
              messages,
              tools,
              summary,
              summaryMarkdown,
              agentWorkSummary,
              preCompactionFacts,
              ...metadata
            } = detail;
            return { kind, atUtc, ...metadata };
          }),
        }}
      />
      {wide ? (
        <div className="snapshot-panes">
          {panes.map((pane) => (
            <section key={pane.key} aria-label={pane.label}>
              <h3>{pane.label}</h3>
              {pane.children}
            </section>
          ))}
        </div>
      ) : (
        <Tabs items={panes} tabBarGutter={20} />
      )}
    </div>
  );
}

export default function CompactionLogDrawer({
  workspaceId,
  sessionId,
  compactionId,
  onClose,
}: {
  workspaceId: string;
  sessionId: string;
  compactionId: string;
  onClose: () => void;
}) {
  const [revision, setRevision] = useState(0);
  const [stages, setStages] = useState<Stage[]>();
  const [failure, setFailure] = useState('');
  const refresh = () => setRevision((value) => value + 1);

  useEffect(() => {
    const controller = new AbortController();
    const { signal } = controller;
    setStages(undefined);
    setFailure('');
    getCompactionSnapshot(workspaceId, sessionId, compactionId, signal)
      .then((data) => {
        if (signal.aborted) return;
        if (!Array.isArray(data)) throw new Error();
        setStages(data);
      })
      .catch((error) => {
        if (signal.aborted) return;
        const status = error?.response?.status;
        setFailure(
          [401, 403, 404].includes(status)
            ? '无法访问这份日志，请确认你有权查看关联会话。'
            : '压缩日志暂时无法读取，请稍后重试。',
        );
      });
    return () => controller.abort();
  }, [workspaceId, sessionId, compactionId, revision]);

  return (
    <ResponsiveDrawer
      open
      title="压缩日志"
      width="min(1440px, 96vw)"
      onClose={onClose}
      extra={<Button onClick={refresh}>刷新</Button>}
    >
      <Alert
        type="warning"
        showIcon
        message="包含未脱敏的会话原文和工具数据，请勿对外分享。"
      />
      <div style={{ marginTop: 16 }}>
        {failure ? (
          <ErrorAlert retry={refresh}>{failure}</ErrorAlert>
        ) : !stages ? (
          <Skeleton label="正在读取压缩日志" rows={6} />
        ) : stages.length ? (
          <Comparison {...{ stages, sessionId, compactionId, refresh }} />
        ) : (
          <EmptyState action={<Button onClick={refresh}>重新读取</Button>}>
            暂无压缩日志。记录可能尚未生成，或已超过保留期限。
          </EmptyState>
        )}
      </div>
    </ResponsiveDrawer>
  );
}
