import { Button, Select } from 'antd';
import React, { useState } from 'react';
import { DiffView } from './DiffView';
import { GitRead, Notice, PhysicalPath } from './GitRead';
import {
  type Branch,
  type Change,
  type Commit,
  type Comparison,
  gitUrl,
  type Page,
  type Scope,
  type Status,
} from './gitApi';

function Compare({ url }: { url: string }) {
  return (
    <GitRead<Comparison> url={url}>
      {({ data }, retry) => <DiffView diff={data} retry={retry} />}
    </GitRead>
  );
}

const codes: Record<string, string> = {
  A: '新增',
  M: '修改',
  D: '删除',
  R: '改名',
  U: '冲突',
  T: '类型变化',
  C: '复制',
  '?': '未跟踪',
};
function label(change: Change) {
  const state = [change.index, change.workingTree]
    .map((code) => codes[code])
    .filter(Boolean);
  return (
    [...new Set(state)].join('、') +
    ' · ' +
    (change.originalPath ? change.originalPath + ' → ' : '') +
    change.path
  );
}

export function LiveChanges({ scope }: { scope: Scope }) {
  const [path, select] = useState<string>();
  return (
    <GitRead<Status> url={gitUrl(scope, 'status')}>
      {({ data }, retry) => {
        const file =
          data.changes.find((entry) => entry.path === path) ?? data.changes[0];
        return (
          <>
            <div className="ps-git-row">
              <strong>
                {data.branch || '当前工作树'} · {data.head?.slice(0, 8)}
              </strong>
              实时改动，尚未锁定
              <Button size="small" onClick={retry}>
                刷新改动
              </Button>
            </div>
            {data.truncated && <span>文件较多，仅显示部分改动。</span>}
            {file ? (
              <>
                <Select
                  showSearch
                  optionFilterProp="label"
                  aria-label="改动文件"
                  value={file.path}
                  onChange={select}
                  options={data.changes.map((item) => ({
                    value: item.path,
                    label: label(item),
                  }))}
                />
                <PhysicalPath path={file.physicalPath} />
                <FileChanges key={file.path} file={file} scope={scope} />
              </>
            ) : (
              <Notice retry={retry}>
                当前工作树没有可见的未提交改动，可刷新或查看提交历史。
              </Notice>
            )}
          </>
        );
      }}
    </GitRead>
  );
}

function FileChanges({ scope, file }: { scope: Scope; file: Change }) {
  const [choice, setChoice] = useState('working-tree');
  const kind = file.index === '?' ? 'untracked' : choice;
  return (
    <>
      {kind !== 'untracked' && (
        <div className="ps-git-row">
          <Button
            size="small"
            aria-pressed={kind === 'working-tree'}
            onClick={() => setChoice('working-tree')}
          >
            全部改动
          </Button>
          {file.index !== '.' && (
            <Button
              size="small"
              aria-pressed={kind === 'staged'}
              onClick={() => setChoice('staged')}
            >
              已暂存
            </Button>
          )}
          {file.workingTree !== '.' && (
            <Button
              size="small"
              aria-pressed={kind === 'unstaged'}
              onClick={() => setChoice('unstaged')}
            >
              未暂存
            </Button>
          )}
        </div>
      )}
      <Compare url={gitUrl(scope, 'diff', { kind, path: file.path })} />
    </>
  );
}

const limit = 20;
export function History({ scope }: { scope: Scope }) {
  // The byte limit can shorten a page. Keep the actual offsets for back navigation.
  const [{ offsets, from }, page] = useState<{
    offsets: number[];
    from?: string;
  }>({ offsets: [0] });
  const offset = offsets[offsets.length - 1];
  const [commit, select] = useState<string>();
  return (
    <GitRead<Page<Commit>>
      url={gitUrl(scope, 'history', { offset, limit, from })}
    >
      {({ data: { items, hasMore, truncated } }, retry) => {
        if (!items.length)
          return (
            <Notice retry={retry}>
              还没有可查看的提交，请刷新或切换工作树。
            </Notice>
          );
        const selected =
          items.find((item) => item.commit === commit) ?? items[0];
        const go = (next: number[]) => {
          select(undefined);
          page({ offsets: next, from: from ?? items[0].commit });
        };
        return (
          <>
            <div className="ps-git-row">
              <Button
                disabled={!offset}
                onClick={() => go(offsets.slice(0, -1))}
              >
                上一页
              </Button>
              第 {offsets.length} 页
              <Button
                disabled={!hasMore || offset + items.length > 100000}
                onClick={() => go([...offsets, offset + items.length])}
              >
                下一页
              </Button>
              {truncated && '本页仅显示部分提交'}
            </div>
            <Select
              showSearch
              aria-label="提交历史"
              optionFilterProp="label"
              value={selected.commit}
              onChange={select}
              options={items.map((item) => ({
                value: item.commit,
                label: [
                  item.commit.slice(0, 8),
                  item.subject,
                  item.author,
                  new Date(item.date).toLocaleString(),
                ].join(' · '),
              }))}
            />
            <Compare
              url={gitUrl(scope, 'diff', {
                kind: 'commit',
                to: selected.commit,
              })}
            />
          </>
        );
      }}
    </GitRead>
  );
}

export function Branches({ scope }: { scope: Scope }) {
  const [left, setLeft] = useState<string>();
  const [right, setRight] = useState<string>();
  return (
    <GitRead<Page<Branch>> url={gitUrl(scope, 'branches')}>
      {({ data: { items, truncated } }, retry) => {
        if (items.length < 2)
          return (
            <Notice retry={retry}>
              至少需要两个本地分支才能对比，可切换到提交历史。
            </Notice>
          );
        const options = items.map((item) => ({
          value: item.name,
          label: item.name + ' · ' + item.commit.slice(0, 8),
        }));
        const target =
          items.find((item) => item.name === right) ??
          items.find((item) => item.current) ??
          items[0];
        const base =
          items.find((item) => item.name === left) ??
          items.find((item) => item.name !== target.name) ??
          items[0];
        return (
          <>
            <div className="ps-git-row">
              <Select
                className="ps-git-select"
                showSearch
                aria-label="基准分支"
                options={options}
                value={base.name}
                onChange={setLeft}
              />
              对比
              <Select
                className="ps-git-select"
                showSearch
                aria-label="目标分支"
                options={options}
                value={target.name}
                onChange={setRight}
              />
            </div>
            {truncated && '分支较多，仅显示部分分支。'}
            {base.commit === target.commit ? (
              <Notice retry={retry}>
                两个分支指向同一提交，请选择其他分支。
              </Notice>
            ) : (
              <Compare
                url={gitUrl(scope, 'diff', {
                  kind: 'range',
                  from: base.commit,
                  to: target.commit,
                })}
              />
            )}
          </>
        );
      }}
    </GitRead>
  );
}
