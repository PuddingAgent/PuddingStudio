import { useViewportMode } from '@/hooks/useViewportMode';
import React from 'react';
import { BugOutlined } from '@ant-design/icons';
import { Button } from 'antd';
import { useTaskBoardStyles } from './styles';

export type TopSection = 'runs' | 'triage' | 'defects' | 'studio' | 'events' | 'schedules';

interface TaskSectionTabsProps {
  topSection: TopSection;
  standalone: boolean;
  openDefectCount: number;
  triageCount?: number;
  onChange: (section: TopSection) => void;
}

export function TaskSectionTabs({ topSection, standalone, openDefectCount, triageCount, onChange }: TaskSectionTabsProps) {
  const { styles, cx } = useTaskBoardStyles();

  const mobile = useViewportMode() === 'mobile';
  const activeTab = React.useRef<HTMLButtonElement>(null);
  React.useEffect(() => {
    if (mobile) activeTab.current?.scrollIntoView?.({ block: 'nearest', inline: 'nearest', behavior: 'smooth' });
  }, [mobile, topSection]);

  return (
    <>
      {!mobile && topSection !== 'runs' && (
        <Button size="small" onClick={() => onChange('runs')}>
          返回任务
        </Button>
      )}
      {!mobile && <span className={styles.headerTitle}>
        {
          {
            runs: standalone ? '任务与工作流' : '任务与需求',
            triage: '问题分诊',
            defects: '缺陷管理（Bug）',
            studio: '工作流编排器',
            events: '事件与触发器',
            schedules: '定时计划',
          }[topSection]
        }
      </span>}
      <div
        role="tablist"
        aria-label="工作台视图切换"
        className={styles.topTabList}
        data-testid="workflows-top-tabs"
      >
        {(
          [
            { value: 'runs', label: '任务' },
            { value: 'triage', label: '待分诊' },
            { value: 'defects', label: '缺陷管理（Bug）' },
            { value: 'studio', label: '工作流' },
            { value: 'events', label: '事件中心' },
            { value: 'schedules', label: '定时计划' },
          ] as const
        ).map((tab) => {
          if (tab.value === 'triage' && triageCount === undefined) return null;
          const isDefect = tab.value === 'defects';
          const active = topSection === tab.value;
          return (
            <button
              key={tab.value}
              ref={active ? activeTab : undefined}
              type="button"
              role="tab"
              aria-selected={active}
              data-testid={`workflows-top-tab-${tab.value}`}
              className={cx(
                styles.topTabBtn,
                isDefect && styles.topTabBtnDefect,
                active && (isDefect ? styles.topTabBtnDefectActive : styles.topTabBtnActive),
              )}
              onClick={() => onChange(tab.value)}
            >
              {isDefect && <BugOutlined style={{ color: '#cf1322' }} />}
              <span>{tab.label}</span>
              {tab.value === 'triage' && !!triageCount && (
                <span role="img" className={styles.defectCountDot} aria-label={`待分诊 ${triageCount} 个`}>{triageCount}</span>
              )}
              {isDefect && openDefectCount > 0 && (
                <span
                  role="img"
                  data-testid="defect-open-count-badge"
                  className={styles.defectCountDot}
                  aria-label={`未闭环缺陷 ${openDefectCount} 个`}
                >
                  {openDefectCount}
                </span>
              )}
            </button>
          );
        })}
      </div>
    </>
  );
}
