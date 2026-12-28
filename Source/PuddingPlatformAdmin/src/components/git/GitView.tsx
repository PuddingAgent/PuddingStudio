import { ReloadOutlined } from '@ant-design/icons';
import { Alert, Button, Segmented, Select, Tag } from 'antd';
import React, { useState } from 'react';
import { DiffView } from './DiffView';
import { GitRead, Notice, PhysicalPath } from './GitRead';
import {
  type Checkout,
  type Comparison,
  type Delivery,
  deliveries,
  gitUrl,
  type Page,
  type Scope,
  type Target,
} from './gitApi';
import { Branches, History, LiveChanges } from './WorkingTree';
import './git.less';

type Props = Scope & {
  task?: Target;
  readOnly?: boolean;
  agentName?: (id: string) => string;
};

export default function GitView({
  workspaceId,
  rootId,
  task,
  readOnly,
  agentName,
}: Props) {
  const [review, setReview] = useState(task);
  const [treeId, selectTree] = useState<string>();
  const scope = { workspaceId, rootId };
  return (
    <div className="ps-git">
      {review ? (
        <>
          <div className="ps-git-row">
            <Tag color="blue">锁定交付快照</Tag>
            <strong>{review.title}</strong>
            <Button onClick={() => setReview(undefined)}>查看工作中改动</Button>
          </div>
          <GitRead<Delivery[]> url={gitUrl(scope, deliveries(review.taskId))}>
            {({ data, rootId }, retry) => (
              <Snapshots
                {...{ workspaceId, rootId, readOnly, retry }}
                task={review}
                items={data}
              />
            )}
          </GitRead>
        </>
      ) : (
        <GitRead<Page<Checkout>> url={gitUrl(scope, 'worktrees')}>
          {({ data, rootId, projectPath }, retry) => {
            const related = data.items.filter(
              (tree) => tree.taskId === task?.taskId,
            );
            const selected =
              treeId === undefined
                ? (related.find((t) => t.occupied) ?? related[0])
                : data.items.find((t) => t.worktreeId === treeId);
            const label = (t: Checkout, includeTask = true) =>
              [
                includeTask && t.title,
                t.branch,
                t.agentId
                  ? agentName?.(t.agentId) || t.agentId
                  : '执行者待确认',
                t.occupied ? '占用中' : '空闲',
                t.locked && 'Git 已锁定',
              ]
                .filter(Boolean)
                .join(' · ');
            return (
              <>
                <div className="ps-git-row">
                  <strong>工作树</strong>
                  <Select
                    className="ps-git-select"
                    aria-label="选择工作树"
                    labelRender={() => selected?.title ?? '项目主目录'}
                    showSearch
                    optionFilterProp="label"
                    value={selected?.worktreeId ?? ''}
                    onChange={selectTree}
                    options={[
                      { value: '', label: '项目主目录' },
                      ...data.items.map((t) => ({
                        value: t.worktreeId,
                        label: label(t),
                      })),
                    ]}
                  />
                  <Button icon={<ReloadOutlined />} onClick={retry}>
                    刷新仓库
                  </Button>
                  {(selected || task) && (
                    <Button
                      onClick={() =>
                        setReview(
                          selected?.taskId === task?.taskId
                            ? task
                            : (selected ?? task),
                        )
                      }
                    >
                      查看交付快照
                    </Button>
                  )}
                </div>
                {task && !selected && treeId === undefined && (
                  <Alert
                    type="info"
                    showIcon
                    message="这张任务卡没有可查看的工作树，当前显示项目主目录。"
                  />
                )}
                {selected && (
                  <div>
                    {label(selected, false)} · {selected.head.slice(0, 8)}
                  </div>
                )}
                {data.truncated && <span>工作树较多，仅显示部分记录。</span>}
                <PhysicalPath
                  path={selected ? selected.worktreePath : projectPath}
                />
                <Repository
                  key={selected?.worktreeId ?? 'project'}
                  scope={{
                    workspaceId,
                    rootId,
                    worktreeId: selected?.worktreeId,
                  }}
                />
              </>
            );
          }}
        </GitRead>
      )}
    </div>
  );
}

function Repository({ scope }: { scope: Scope }) {
  const [tab, setTab] = useState('工作中');
  return (
    <>
      <Segmented
        value={tab}
        options={['工作中', '提交历史', '分支对比']}
        onChange={setTab}
      />
      {tab === '工作中' && <LiveChanges scope={scope} />}
      {tab === '提交历史' && <History scope={scope} />}
      {tab === '分支对比' && <Branches scope={scope} />}
    </>
  );
}

function Snapshots({
  workspaceId,
  rootId,
  task,
  readOnly,
  items,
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
