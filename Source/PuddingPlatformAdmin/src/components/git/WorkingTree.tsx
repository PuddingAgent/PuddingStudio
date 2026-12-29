import { SwapOutlined } from '@ant-design/icons';
import { Dropdown } from 'antd';
import React from 'react';
import type { ListProps } from './GitConsolePanel';
import { type Branch, type Page, gitUrl } from './gitApi';
import { GitEmptyState, GitRead } from './GitRead';
import { ManifestList } from './HistoryList';

// S7 also uses the per-file comparison, keeping both revisions pinned to SHAs.
export function Branches(props: ListProps) {
  const { scope, memory, update } = props;
  return (
    <GitRead<Page<Branch>> url={gitUrl(scope, 'branches')}>
      {({ data: { items, truncated } }) => {
        if (items.length < 2)
          return (
            <GitEmptyState
              action={
                <button
                  type="button"
                  onClick={() => update({ section: 'history', scroll: 0 })}
                >
                  查看提交历史
                </button>
              }
            >
              至少需要两个本地分支才能对比
            </GitEmptyState>
          );
        const right =
          items.find((b) => b.commit === memory.compare) ??
          items.find((b) => b.current) ??
          items[0];
        const left =
          items.find((b) => b.commit === memory.base) ??
          items.find((b) => b.name !== right.name) ??
          items[0];
        const select = (base: string, compare: string) =>
          update({
            base,
            compare,
            manifestCount: 0,
            selected: undefined,
            scroll: 0,
          });
        const field = (label: string, b: Branch, base: boolean) => (
          <Dropdown
            trigger={['click']}
            menu={{
              items: items.map((item) => ({
                key: item.name,
                label: item.name + ' · ' + item.commit.slice(0, 8),
                onClick: () =>
                  select(
                    base ? item.commit : left.commit,
                    base ? right.commit : item.commit,
                  ),
              })),
            }}
          >
            <button type="button" title={b.name} aria-label={label + '分支'}>
              {label}
              <strong className="git-ellipsis">{b.name}</strong>
              <code>{b.commit.slice(0, 8)}</code>
            </button>
          </Dropdown>
        );
        return (
          <>
            <div className="git-branches">
              <div>
                {field('基准', left, true)}
                {field('对比', right, false)}
              </div>
              <button
                type="button"
                title="对调分支"
                aria-label="对调分支"
                onClick={() => select(right.commit, left.commit)}
              >
                <SwapOutlined rotate={90} />
              </button>
            </div>
            {truncated && <span>分支较多，仅显示部分分支。</span>}
            {left.commit === right.commit ? (
              <GitEmptyState
                action={
                  <button
                    type="button"
                    onClick={() =>
                      update({ base: undefined, compare: undefined })
                    }
                  >
                    重置选择
                  </button>
                }
              >
                两个分支指向同一提交
              </GitEmptyState>
            ) : (
              <ManifestList
                key={left.commit + right.commit}
                {...props}
                from={left.commit}
                to={right.commit}
                onClose={() => update({ section: 'history', scroll: 0 })}
              />
            )}
          </>
        );
      }}
    </GitRead>
  );
}
