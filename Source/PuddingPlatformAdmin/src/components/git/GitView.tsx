import { Button, Select, Tag } from 'antd';
import React, { useState } from 'react';
import { DiffView } from './DiffView';
import { GitRead, Notice } from './GitRead';
import {
  type Comparison,
  type Delivery,
  deliveries,
  gitUrl,
  type Target,
} from './gitApi';
import { GitConsolePanel, type ConsoleProps } from './GitConsolePanel';
import './git.less';

type Props = ConsoleProps;

export default function GitView(props: Props) {
  const { workspaceId, rootId, task, readOnly, onPopOut, onOpen } = props;
  const [review, setReview] = useState(task);
  if (!review) {
    return <GitConsolePanel {...props} View={GitView} onReview={setReview} />;
  }
  return (
    <div className="ps-git git-review">
      <div className="ps-git-row">
        <Tag color="blue">锁定交付快照</Tag>
        <strong>{review.title}</strong>
        <Button onClick={() => setReview(undefined)}>查看工作中改动</Button>
      </div>
      <GitRead<Delivery[]>
        url={gitUrl({ workspaceId, rootId }, deliveries(review.taskId))}
      >
        {({ data, rootId }, retry) => (
          <Snapshots
            {...{ workspaceId, rootId, readOnly, retry }}
            onPopOut={onPopOut ?? onOpen}
            task={review}
            items={data}
          />
        )}
      </GitRead>
    </div>
  );
}

function Snapshots({
  workspaceId,
  rootId,
  task,
  readOnly,
  items,
  onPopOut,
  retry,
}: Props & { task: Target; items: Delivery[]; retry: () => void }) {
  const [id, select] = useState<string>();
  const [compare, setCompare] = useState(false);
  const current = id
    ? items.find((item) => item.deliveryId === id)
    : task.currentGateRunId
      ? items.find((item) => item.deliveryId === task.currentGateRunId)
      : task.deliveryRevision
        ? items.find((item) => item.revision === task.deliveryRevision)
        : items[0];
  const previous =
    current && items.find((item) => item.revision < current.revision);
  const base = compare && previous ? previous : undefined;
  return (
    <>
      <div className="ps-git-row">
        {!!items.length && (
          <Select
            aria-label="交付轮次"
            className="ps-git-select"
            value={current?.deliveryId}
            placeholder="选择其他交付轮次"
            onChange={(value) => {
              select(value);
              setCompare(false);
            }}
            options={items.map((item) => ({
              value: item.deliveryId,
              label:
                '第 ' +
                item.revision +
                ' 轮 · ' +
                (item.headCommit?.slice(0, 8) || '版本不可用') +
                ' · ' +
                new Date(item.frozenAt).toLocaleString(),
            }))}
          />
        )}
        {previous && (
          <Button aria-pressed={compare} onClick={() => setCompare(!compare)}>
            {compare ? '与交付基线对比' : '与上一版对比'}
          </Button>
        )}
        <Button onClick={retry}>刷新交付列表</Button>
      </div>
      {!current ? (
        <Notice retry={retry}>
          本轮暂无可查看的锁定快照，可查看工作中改动或选择其他轮次。
        </Notice>
      ) : (
        <>
          <div>
            第 {current.revision} 轮交付 ·{' '}
            {base ? '对比第 ' + base.revision + ' 轮' : '对比交付基线'} ·
            快照仅记录当时的改动，验收结果请查看任务卡。
          </div>
          <GitRead<Comparison>
            url={gitUrl(
              { workspaceId, rootId },
              deliveries(task.taskId) +
                '/' +
                encodeURIComponent(current.deliveryId) +
                '/diff',
              { previousDeliveryId: base?.deliveryId },
            )}
          >
            {({ data }, reload) => {
              if (
                data.kind !== (base ? 'delivery-comparison' : 'delivery') ||
                data.headCommit !== current.headCommit ||
                data.baseCommit !== (base?.headCommit ?? current.baseCommit)
              ) {
                return (
                  <Notice retry={retry}>
                    无法核对本轮交付版本，请刷新交付列表。
                  </Notice>
                );
              }
              return (
                <DiffView
                  diff={data}
                  rootId={rootId}
                  onPopOut={onPopOut}
                  retry={reload}
                  review={{
                    workspaceId,
                    taskId: task.taskId,
                    delivery: current,
                    previous: base,
                    readOnly,
                  }}
                />
              );
            }}
          </GitRead>
        </>
      )}
    </>
  );
}
