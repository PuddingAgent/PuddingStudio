import { plainText } from '@/taskPresentation';
import React from 'react';
import { useChatMessageStyles } from '../styles/messageStyleContext';
import { normalizeCompactionRecordId } from '../utils/chatStateUtils';
import type { CurrentRunActivity } from './processPreview';

const CompactionLogDrawer = React.lazy(() => import('./CompactionLogDrawer'));

export const COMPACTION_VERIFICATION_LEASE_MS = 30_000;
export const CompactionRetryContext = React.createContext<(() => Promise<void>) | undefined>(undefined);

const elapsed = (ms: number, compact = false) => {
  const seconds = Math.max(0, Math.floor(ms / 1000));
  const minutes = String(Math.floor(seconds / 60));
  return (compact ? minutes : minutes.padStart(2, '0')) + ':' + String(seconds % 60).padStart(2, '0');
};

const format = (value: number) => value.toLocaleString('zh-CN');

const validTime = (value?: number): value is number =>
  value !== undefined && Number.isFinite(value) && !Number.isNaN(new Date(value).getTime());

const CompactionTime = ({ timestamp }: { timestamp: number }) => {
  const date = new Date(timestamp);
  return <time dateTime={date.toISOString()}>{date.toLocaleString('zh-CN', { hour12: false })}</time>;
};

const progressLabels = {
  running: '正在整理上下文', checking: '正在确认整理请求', unknown: '整理状态待确认',
};

const CompactionGlyph = ({ kind, animated }: { kind: string; animated: boolean }) => (
  <svg width="14" height="14" viewBox="0 0 24 24" fill="none" stroke="currentColor"
    strokeWidth="2" strokeLinecap="round" strokeLinejoin="round" aria-hidden="true"
    data-glyph={kind} data-testid={animated ? 'compaction-animation' : undefined}>
    {kind === 'completed' ? <path d="m5 12 4 4 10-10" />
      : kind === 'failed' ? <path d="M12 3 2 21h20L12 3Zm0 7v4m0 3v.1" />
      : kind === 'pause' ? <><circle cx="12" cy="12" r="9"/><path d="M10 9v6m4-6v6"/></>
      : kind === 'spin' ? <path d="M21 12a9 9 0 1 1-9-9" />
      : <path d="M3 8l9-5 9 5-9 5-9-5Zm0 5 9 5 9-5M3 18l9 5 9-5" />}
  </svg>
);

function LogButton(props: { workspaceId: string; sessionId: string; compactionId: string }) {
  const { styles } = useChatMessageStyles();
  const [open, setOpen] = React.useState(false);
  return <>
    <button type="button" className={styles.compactionLog} aria-haspopup="dialog" onClick={event => {
      event.stopPropagation();
      setOpen(true);
    }}>查看压缩日志</button>
    {open && <React.Suspense fallback={<span role="status">正在打开日志…</span>}>
      <CompactionLogDrawer {...props} onClose={() => setOpen(false)} />
    </React.Suspense>}
  </>;
}

/** Only recently verified work may animate; details and timers never enter the live region. */
const CompactionCard: React.FC<{
  activity: CurrentRunActivity;
  workspaceId?: string;
  sessionId?: string | null;
}> = ({ activity, workspaceId, sessionId }) => {
  const { styles } = useChatMessageStyles();
  const compact = activity.compaction;
  const sourceId = compact?.sourceSessionId || sessionId;
  const recordId = normalizeCompactionRecordId(compact?.id);
  const logButton = workspaceId && sourceId && recordId !== 'unidentified-compaction' ? (
    <LogButton key={JSON.stringify([workspaceId, sessionId, sourceId, recordId])}
      workspaceId={workspaceId} sessionId={sourceId} compactionId={recordId} />
  ) : null;
  const titleId = React.useId();
  const retry = React.useContext(CompactionRetryContext);
  const [copyLabel, setCopyLabel] = React.useState('复制');
  const [retrying, setRetrying] = React.useState(false);
  const [now, setNow] = React.useState(Date.now);
  const currentTime = Math.max(now, Date.now());
  const running = compact?.state === 'running' && validTime(compact.verifiedAt) &&
    currentTime - compact.verifiedAt < COMPACTION_VERIFICATION_LEASE_MS;
  const state = compact?.state === 'running' && !running ? 'unknown' : compact?.state ?? 'unknown';
  const stage = running ? compact?.stage : undefined;
  const prepared = stage === 'prepared';
  const blocking = stage === 'waiting' || (stage === 'applying' && !compact?.manual);
  const merging = running && compact?.merging && (stage === 'preparing' || stage === 'waiting');
  const total = compact?.totalParts ?? 0;
  const done = compact?.completedParts ?? 0;
  const showParts = running && !prepared && compact?.completedParts !== undefined && stage !== 'applying' &&
    Number.isSafeInteger(total) && total > 1 && Number.isSafeInteger(done) && done >= 0 && done <= total;
  const animated = running && !prepared;
  React.useEffect(() => {
    if (!running) return;
    const timer = window.setInterval(() => setNow(Date.now()), 1000);
    return () => window.clearInterval(timer);
  }, [running, compact?.id]);

  const labels = {
    running: '上下文整理中', checking: '整理请求待确认', completed: '已整理',
    skipped: '上下文保持不变', failed: '未完成', unknown: '整理状态待确认',
  };
  const stageTitle = merging ? '合并摘要' : prepared ? '摘要已就绪'
    : stage === 'applying' ? '保存摘要' : undefined;
  const title = stageTitle ?? labels[state];
  const detail = (activity.outputFull || activity.outputPreview)?.trim();
  const failureReason = state === 'failed' ? detail?.match(/^(摘要仍然过长|模型未能生成完整摘要|摘要生成长时间没有进展)[^\n]*/)?.[0] : undefined;
  const localOnly = state === 'completed' && compact?.durableCheckpoint === false;
  const before = compact?.beforeTokens;
  const after = compact?.afterTokens;
  const savings = state === 'completed' && before !== undefined && after !== undefined && before > after
    ? before - after : undefined;
  const summary = state === 'completed' && compact?.summaryMarkdown;
  const bytesExceeded = state === 'failed' && (compact?.summaryBytes ?? 0) > (compact?.summaryBudgetTextBytes ?? Infinity)
    && (compact?.summaryTokens ?? 0) <= (compact?.summaryBudgetTokens ?? Infinity);
  const used = bytesExceeded ? compact?.summaryBytes : compact?.summaryTokens;
  const budget = bytesExceeded ? compact?.summaryBudgetTextBytes : compact?.summaryBudgetTokens;
  const exceeded = state === 'failed' && used !== undefined && budget !== undefined && budget > 0 && used > budget;
  const progress = showParts && !merging ? 100 * done / total : undefined;
  const line = exceeded ? 'limit' : progress !== undefined ? 'parts' : animated ? 'busy' : undefined;
  const fill = exceeded ? 100 * budget / used : progress;
  const canRetry = state === 'failed' && !!retry;
  const badge = blocking ? '请求暂缓' : prepared ? '等待切换'
    : running ? compact?.background ? '后台整理' : '进行中'
    : state === 'completed' ? localOnly ? '本轮生效' : '已保存' : state === 'failed' ? '需关注'
    : state === 'checking' || state === 'unknown' ? '待确认' : '未改动';
  const hint = blocking ? '整理完成后将继续回复。你仍可发送消息。'
    : prepared ? '将在合适的请求间隙切换，当前任务继续。'
    : running && compact?.manual ? '整理完成后将切换到新会话，原始记录仍保留。'
    : running ? compact?.background ? '不影响当前任务，你可以继续发送消息。' : '正在提取关键信息，原始记录仍保留。'
    : state === 'checking' ? '正在获取最新进度，无需重复提交。'
    : state === 'unknown' ? '暂时无法确认状态，连接恢复后会自动更新。无需重复提交。'
    : state === 'failed' ? failureReason ?? '未能完成整理，原始会话仍保留。'
    : state === 'skipped' ? '本次没有替换上下文，原始会话仍保留。'
    : localOnly ? '仅本轮使用了摘要，原始会话仍保留。'
    : '关键信息已整理为摘要，原始会话仍保留。';
  const duration = state !== 'checking' && state !== 'unknown' &&
    validTime(compact?.startedAt) && (running || validTime(compact?.endedAt))
    ? (running ? currentTime : compact!.endedAt!) - compact!.startedAt! : undefined;
  const showDetail = detail && !/^(正在压缩上下文|未收到结束记录|上下文压缩完成|上下文整理完成)/.test(detail);
  const metric = exceeded ? format(used) + ' / ' + format(budget) + (bytesExceeded ? ' B' : '')
    : savings ? '−' + format(savings) + ' tok'
    : showParts && !merging ? done + '/' + total
    : running && compact?.background && !prepared ? '后台'
    : running && blocking ? '请求暂缓'
    : state === 'failed' && failureReason?.startsWith('摘要仍然过长') ? '摘要超限'
    : localOnly ? '本轮生效' : undefined;

  const metadata = <dl className={styles.compactionMetadata}>
      {duration !== undefined && state === 'failed' && <><dt>耗时</dt><dd>{elapsed(duration)}</dd></>}
      {before !== undefined && compact?.effectiveInputLimit && !savings
        ? <><dt>整理前 / 可用上限</dt><dd>{format(before)} / {format(compact.effectiveInputLimit)} Token</dd></> : null}
      {used === undefined && budget !== undefined && <><dt>摘要上限</dt><dd>{format(budget)} Token</dd></>}
      {used !== undefined && <><dt>摘要用量</dt><dd>{format(used)}{budget ? ' / ' + format(budget) : ''} {bytesExceeded ? '字节' : 'Token'}</dd></>}
      {validTime(compact?.startedAt) && <>
        <dt>{state === 'checking' ? '请求时间' : '开始时间'}</dt>
        <dd><CompactionTime timestamp={compact.startedAt} /></dd>
      </>}
      {validTime(compact?.endedAt) && <><dt>结束时间</dt><dd><CompactionTime timestamp={compact.endedAt} /></dd></>}
      {compact?.id && <><dt>记录 ID</dt><dd>{compact.id}</dd></>}
      {compact?.skippedRecords && compact.skippedRecords.length > 0 && (
        <>
          <dt>未改动检查</dt>
          <dd data-testid="compaction-skipped-summary">
            已折叠 {compact.skippedRecords.length} 次
            {compact.skippedRecords[0]?.reason ? `（最新：${plainText(compact.skippedRecords[0].reason)}）` : ''}
          </dd>
        </>
      )}
    </dl>;

  const detailTitle = state === 'checking' ? progressLabels.checking
    : running && !compact?.background && !blocking && !stageTitle
      ? progressLabels.running : badge;
  const details = <div className={styles.compactionDetailBody}>
    <div><strong>{detailTitle}</strong> · {hint}</div>
    {showParts && <div>已完成 {done}/{total} 段{merging && '，正在合并分段摘要。'}</div>}
    {savings && before !== undefined && after !== undefined && <div>
      {format(before)} → {format(after)} Token · −{Math.round(savings / before * 100)}%
      <progress className={styles.compactionRatio} aria-label="整理后保留的上下文用量" value={after} max={before} />
    </div>}
    {summary && <div>
      <button type="button" className={styles.compactionCopy} onClick={async event => {
        event.stopPropagation();
        try { await navigator.clipboard.writeText(summary); setCopyLabel('已复制'); }
        catch { setCopyLabel('复制失败，请选中摘要手动复制'); }
      }}>{copyLabel}</button>
      <strong>摘要</strong>
      <pre className={styles.compactionReason}>{summary}</pre>
    </div>}
    {showDetail && detail !== hint && detail !== detailTitle && <pre className={styles.compactionReason}>{failureReason ? detail.slice(failureReason.length).trim() : detail}</pre>}
    {canRetry && <div>重试会重新整理当前会话，成功后切换到新会话。原始记录仍保留。</div>}
    {metadata}
    {!!compact?.relatedRequests?.length && (
      <ol className={styles.compactionRequests} aria-label="其他整理请求">
        {compact.relatedRequests.map(record => (
          <li key={record.id}>
            {validTime(record.timestamp) && <CompactionTime timestamp={record.timestamp} />}
            {progressLabels[record.state]}
            {record.message && !record.message.startsWith('正在压缩上下文') && record.message !== progressLabels[record.state]
              ? ' · ' + plainText(record.message) : null}
            <div>记录 ID · {record.id}</div>
          </li>
        ))}
      </ol>
    )}
    {compact?.previousFailures?.map(record => (
      <details key={record.id} className={styles.compactionDisclosure}>
        <summary className={styles.compactionDetailToggle}>
          上次整理未完成
          {validTime(record.startedAt) && validTime(record.endedAt) && ' · 耗时 ' + elapsed(record.endedAt - record.startedAt)}
          <span className={styles.compactionChevron} aria-hidden="true">⌄</span>
        </summary>
        {record.reason && <pre className={styles.compactionReason}>{record.reason}</pre>}
        <dl className={styles.compactionMetadata}><dt>记录 ID</dt><dd>{record.id}</dd></dl>
      </details>
    ))}
  </div>;
  return (
    <section className={styles.compactionCard} data-testid="compaction-card" data-state={state}
      data-stage={stage} data-blocking={blocking} data-log={!!logButton} aria-labelledby={titleId}>
      <span className={styles.compactionAnnouncement} role="status" aria-live="polite" aria-atomic="true">
        {state === 'checking' || state === 'unknown' ? title : title + ' · ' + badge}
      </span>
      <details className={styles.compactionDisclosure}>
        <summary className={styles.compactionHeader} data-line={line} data-retry={canRetry}
          style={fill === undefined ? undefined : { '--fill': fill + '%' } as React.CSSProperties}
          title={badge + ' · ' + hint}>
          <CompactionGlyph kind={animated ? blocking ? 'pause' : 'spin' : state} animated={animated} />
          <span id={titleId} className={styles.compactionTitle}>{title}</span>
          {metric && <span className={styles.compactionMetric}>{metric}</span>}
          <span className={styles.compactionEnd}>
            {duration !== undefined && state !== 'failed' &&
              <><span aria-hidden="true">·</span><span data-testid="compaction-elapsed">{elapsed(duration, running)}</span></>}
            {!!compact?.previousFailures?.length && <span className={styles.compactionDot}
              title={'含 ' + compact.previousFailures.length + ' 次未完成记录'} />}
            <span className={styles.compactionAnnouncement}>详情</span>
            <svg width="14" height="14" viewBox="0 0 16 16" aria-hidden="true">
              <path d="m4 6 4 4 4-4" fill="none" stroke="currentColor" strokeWidth="1.5" strokeLinecap="round" />
            </svg>
          </span>
        </summary>
        {details}
      </details>
      {logButton}
      {canRetry && <button type="button" className={styles.compactionRetry} disabled={retrying}
        title="重新整理当前会话，成功后切换到新会话" onClick={async event => {
          event.stopPropagation();
          setRetrying(true);
          try { await retry(); } finally { setRetrying(false); }
        }}>{retrying ? '已请求' : '重试'}</button>}
    </section>
  );
};

export default CompactionCard;
