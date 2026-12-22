import {
  ReloadOutlined,
  RightOutlined,
  SearchOutlined,
} from '@ant-design/icons';
import { Button, Input, Spin } from 'antd';
import React, { useEffect, useState } from 'react';
import {
  getSessionSubAgents,
  type SubAgentStatusDto,
} from '@/services/platform/api';
import { deriveAvatar } from './avatar';
import { describeRunStatus, formatRunStartedAt } from './runs';
import { useSubAgentPoolStyles } from './SubAgentPoolPanel.styles';

const displayName = (agent: SubAgentStatusDto) => {
  const name = agent.displayName?.trim();
  if (name && name !== 'spawn_sub_agent') return name;
  return `${agent.templateId?.trim() || '子智能体'} · ${agent.subSessionId.slice(-6)}`;
};

const SessionEntry: React.FC<{ agent: SubAgentStatusDto }> = ({ agent }) => {
  const { styles, cx } = useSubAgentPoolStyles();
  const name = displayName(agent);
  const { initial, hue } = deriveAvatar(name, agent.subSessionId);
  const status = agent.status.toLowerCase();
  const tone =
    {
      running: styles.badgeBusy,
      completed: styles.badgeSuccess,
      failed: styles.badgeDead,
      timed_out: styles.badgeSleeping,
      budget_exhausted: styles.badgeSleeping,
      interrupted: styles.badgeSleeping,
    }[status] ?? styles.badgeIdle;
  const task = agent.taskSummary?.trim();
  const responsibility = agent.responsibility?.trim();
  const summary = task || responsibility;
  const fields = [
    [
      '职责',
      responsibility !== task && responsibility !== name
        ? responsibility
        : null,
    ],
    ['任务', task],
    ['结果摘要', agent.resultSummary?.trim()],
    ['模型', agent.modelId],
    ['模板', agent.templateId],
    ['开始时间', formatRunStartedAt(agent.spawnedAt)],
    ['结束时间', agent.completedAt && formatRunStartedAt(agent.completedAt)],
    ['子会话 ID', agent.subSessionId],
    ['运行 ID', agent.runId !== agent.subSessionId ? agent.runId : null],
  ];

  return (
    <li className={styles.treeItem}>
      <details className={styles.sessionEntry}>
        <summary className={styles.item}>
          <span
            aria-hidden
            className={styles.avatar}
            style={{ '--sa-avatar-hue': hue } as React.CSSProperties}
          >
            {initial}
          </span>
          <span className={styles.itemMain}>
            <span className={styles.itemName}>{name}</span>
            {summary && summary !== name && (
              <span className={styles.itemRole}>{summary}</span>
            )}
            <span className={styles.itemMeta}>
              {formatRunStartedAt(agent.spawnedAt)} ·{' '}
              {agent.modelId || '模型未记录'}
            </span>
          </span>
          <span className={cx(styles.badge, tone)}>
            {describeRunStatus(status)}
          </span>
          <RightOutlined aria-hidden className={styles.disclosure} />
        </summary>
        <dl className={styles.sessionFields}>
          {fields.map(([label, value]) =>
            value ? (
              <div key={label} className={styles.detailRow}>
                <dt className={styles.detailLabel}>{label}</dt>
                <dd className={styles.detailValue}>{value}</dd>
              </div>
            ) : null,
          )}
        </dl>
      </details>
    </li>
  );
};

// 会话接口每个子会话返回一条最近状态，不能用常驻池的名称查询履历或执行管理动作。
export const SessionSubAgents: React.FC<{ sessionId: string }> = ({
  sessionId,
}) => {
  const { styles, cx } = useSubAgentPoolStyles();
  const [state, setState] = useState<'loading' | 'error' | SubAgentStatusDto[]>(
    'loading',
  );
  const [keyword, setKeyword] = useState('');
  const [revision, setRevision] = useState(0);
  const reload = () => setRevision((n) => n + 1);

  useEffect(() => {
    let active = true;
    setState('loading');
    getSessionSubAgents(sessionId)
      .then((agents) => {
        if (!active) return;
        setState(agents.filter((agent) => agent.parentSessionId === sessionId));
      })
      .catch(() => {
        if (active) setState('error');
      });
    return () => {
      active = false;
    };
  }, [sessionId, revision]);

  if (state === 'loading') {
    return (
      <div className={styles.stateBox} role="status">
        <Spin />
        正在加载本次会话的子智能体…
      </div>
    );
  }

  if (state === 'error' || state.length === 0) {
    const failed = state === 'error';
    return (
      <div className={styles.stateBox} role={failed ? 'alert' : 'status'}>
        <span className={cx(styles.stateTitle, failed && styles.stateError)}>
          {failed ? '未能加载本次会话的子智能体' : '本次会话暂无子智能体'}
        </span>
        <span className={styles.stateText}>
          {failed
            ? '无法获取会话记录，请稍后重试。'
            : '助手在这次会话中派出子智能体后，你可以在这里查看进度和结果。'}
        </span>
        <Button size="small" icon={<ReloadOutlined />} onClick={reload}>
          {failed ? '重试' : '刷新'}
        </Button>
      </div>
    );
  }

  const needle = keyword.trim().toLowerCase();
  const visible = needle
    ? state.filter((agent) =>
        [
          displayName(agent),
          agent.taskSummary,
          agent.responsibility,
          agent.subSessionId,
        ].some((value) => value?.toLowerCase().includes(needle)),
      )
    : state;

  return (
    <section className={styles.host} aria-label="本次会话的子智能体">
      <div className={cx(styles.toolbar, styles.sessionToolbar)}>
        <Input
          className={styles.search}
          allowClear
          size="small"
          prefix={<SearchOutlined />}
          placeholder="按名称、任务或子会话 ID 搜索"
          aria-label="搜索本次会话子智能体"
          value={keyword}
          onChange={(event) => setKeyword(event.target.value)}
        />
        <span className={styles.count} role="status">
          共 {state.length} 个{needle && `（匹配 ${visible.length} 个）`}
        </span>
        <Button size="small" icon={<ReloadOutlined />} onClick={reload}>
          刷新
        </Button>
      </div>
      {visible.length ? (
        <ul className={styles.tree} aria-label="本次会话子智能体列表">
          {visible.map((agent) => (
            <SessionEntry key={agent.subSessionId} agent={agent} />
          ))}
        </ul>
      ) : (
        <div className={styles.stateBox}>
          <span className={styles.stateText}>没有符合搜索条件的子智能体</span>
          <Button size="small" onClick={() => setKeyword('')}>
            清除搜索
          </Button>
        </div>
      )}
    </section>
  );
};
