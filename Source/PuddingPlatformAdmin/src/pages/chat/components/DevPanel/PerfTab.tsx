import {
  CopyOutlined,
  DownloadOutlined,
  PauseCircleOutlined,
  PlayCircleOutlined,
  SyncOutlined,
} from '@ant-design/icons';
import { Button, Switch, Typography } from 'antd';
import React from 'react';
import type {
  PuddingPerfCaptureMetadata,
  PuddingPerfDiagnosticSnapshot,
  PuddingPerfEvent,
} from '@/utils/debug';
import { useChatStyles } from '../../styles';
import CountsWorkflowPanel from './CountsWorkflowPanel';
import PerfEventList from './PerfEventList';
import PerfMetricsGrid from './PerfMetricsGrid';

const { Paragraph, Text } = Typography;

interface PerfTabProps {
  perfEvents: PuddingPerfEvent[];
  perfSummary: Record<string, unknown> | null;
  diagnosticsEnabled: boolean;
  diagnosticSnapshot: PuddingPerfDiagnosticSnapshot;
  diagnosticCopiedAt: number | null;
  captureState: PuddingPerfCaptureMetadata;
  updateDiagnosticsEnabled: (enabled: boolean) => void;
  copyDiagnosticSnapshot: () => Promise<void>;
  startCapture: () => void;
  stopCapture: () => void;
  downloadDiagnosticSnapshot: () => void;
  clearPerf: () => void;
  formatMetric: (value: number | null, suffix?: string) => string;
  getEventTone: (name: string) => string;
  getNestedNumber: (
    obj: Record<string, unknown> | null,
    path: string,
  ) => number | null;
}

const PerfTab: React.FC<PerfTabProps> = ({
  perfEvents,
  perfSummary,
  diagnosticsEnabled,
  diagnosticSnapshot,
  diagnosticCopiedAt,
  captureState,
  updateDiagnosticsEnabled,
  copyDiagnosticSnapshot,
  startCapture,
  stopCapture,
  downloadDiagnosticSnapshot,
  clearPerf,
  formatMetric,
  getEventTone,
  getNestedNumber,
}) => {
  const { styles } = useChatStyles();

  return (
    <div className={styles.devPanelSection}>
      <div className={styles.devPerfToolbar}>
        <div
          style={{
            display: 'inline-flex',
            alignItems: 'center',
            gap: 8,
            flexWrap: 'wrap',
          }}
        >
          <Text type="secondary" style={{ fontSize: 12 }}>
            前端输出性能 · 最近{' '}
            {formatMetric(getNestedNumber(perfSummary, 'totalEvents'))} 条事件
          </Text>
          <Text style={{ fontSize: 12 }}>诊断模式</Text>
          <Switch
            size="small"
            aria-label="诊断模式"
            checked={diagnosticsEnabled}
            checkedChildren="开"
            unCheckedChildren="关"
            onChange={updateDiagnosticsEnabled}
          />
        </div>
        <div className={styles.devPerfToolbarActions}>
          <Button
            size="small"
            icon={<CopyOutlined />}
            disabled={!diagnosticsEnabled}
            onClick={() => {
              void copyDiagnosticSnapshot();
            }}
          >
            {diagnosticCopiedAt ? '已复制' : '复制诊断'}
          </Button>
          <Button
            size="small"
            icon={<PlayCircleOutlined />}
            disabled={
              !diagnosticsEnabled || captureState.status === 'recording'
            }
            onClick={startCapture}
          >
            开始采集
          </Button>
          <Button
            size="small"
            icon={<PauseCircleOutlined />}
            disabled={
              !diagnosticsEnabled || captureState.status !== 'recording'
            }
            onClick={stopCapture}
          >
            停止采集
          </Button>
          <Button
            size="small"
            icon={<DownloadOutlined />}
            disabled={!diagnosticsEnabled}
            onClick={downloadDiagnosticSnapshot}
          >
            下载快照
          </Button>
          <Button size="small" icon={<SyncOutlined />} onClick={clearPerf}>
            清空
          </Button>
        </div>
      </div>

      <div className={styles.devPerfDiagnosisList}>
        {diagnosticSnapshot.diagnosis.map((item) => (
          <div
            key={item.code}
            className={styles.devPerfDiagnosisItem}
            data-severity={item.severity}
          >
            <Text strong>{item.title}</Text>
            <Text type="secondary">{item.evidence}</Text>
          </div>
        ))}
      </div>

      <PerfMetricsGrid perfSummary={perfSummary} />

      <CountsWorkflowPanel
        perfSummary={perfSummary}
        topWorkflowSteps={diagnosticSnapshot.top.workflowSteps}
        formatMetric={formatMetric}
        getEventTone={getEventTone}
      />

      <PerfEventList perfEvents={perfEvents} getEventTone={getEventTone} />
      <Paragraph className={styles.devPanelHint}>
        复制诊断信息会包含耗时摘要、可能的原因和近期事件。请核对内容后再分享。
      </Paragraph>
    </div>
  );
};

export default React.memo(PerfTab);
