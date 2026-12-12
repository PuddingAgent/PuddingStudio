import * as React from 'react';
import { useState } from 'react';
import { Button, Tooltip } from 'antd';
import {
  FileTextOutlined,
  RightOutlined,
  StarFilled,
  PlusOutlined,
} from '@ant-design/icons';
export type Page = {
  id: string;
  parentId?: string;
  kind: 'library' | 'node' | 'book' | 'note';
  title: string;
  updatedAt: number;
  importance?: number;
  content?: string;
};
export const isImportant = (page: Page) => (page.importance ?? 0) >= 0.7;
export function pagePath(id: string, pages: Map<string, Page>) {
  const result: Page[] = [];
  const seen = new Set<string>();
  let page = pages.get(id);
  while (page && !seen.has(page.id)) {
    seen.add(page.id);
    result.unshift(page);
    page = pages.get(page.parentId || '');
  }
  return result;
}
type Props = {
  childrenByPage: Map<string, Page[]>;
  selected: string;
  expanded: Set<string>;
  toggle: (id: string) => void;
  open: (page: Page) => void;
  add: (page: Page) => void;
};
export default function MemoryPageTree(props: Props) {
  const [limits, setLimits] = useState<Record<string, number>>({});
  const render = (parent: string, ancestors: string[]): React.ReactNode => {
    const rows = props.childrenByPage.get(parent) || [];
    const limit = Math.max(
      limits[parent] || 60,
      rows.findIndex((p) => p.id === props.selected) + 1,
    );
    return (
      <>
        {rows.slice(0, limit).map((page) => {
          if (ancestors.includes(page.id)) return null;
          const children = props.childrenByPage.get(page.id);
          const expanded = props.expanded.has(page.id);
          return (
            <React.Fragment key={page.id}>
              <div
                className="mn-row"
                data-selected={props.selected === page.id}
                style={{ paddingLeft: Math.min(8, ancestors.length) * 14 + 3 }}
              >
                {children?.length ? (
                  <button
                    type="button"
                    aria-label={(expanded ? '收起 ' : '展开 ') + page.title}
                    aria-expanded={expanded}
                    onClick={() => props.toggle(page.id)}
                  >
                    <RightOutlined rotate={expanded ? 90 : 0} />
                  </button>
                ) : (
                  <span className="mn-indent" />
                )}
                <Tooltip
                  mouseEnterDelay={0.6}
                  title={page.title}
                  placement="right"
                >
                  <button
                    type="button"
                    className="mn-label"
                    aria-current={
                      props.selected === page.id ? 'page' : undefined
                    }
                    onClick={() => props.open(page)}
                  >
                    {isImportant(page) ? (
                      <StarFilled className="mn-gold" />
                    ) : (
                      <FileTextOutlined />
                    )}
                    <span>{page.title.replace(/^\d{2}\.\d{2}\.\d{3,}\.(\d{2}) · /, '$1 · ')}</span>
                  </button>
                </Tooltip>
                <button
                  type="button"
                  className="mn-add"
                  aria-label={'在 ' + page.title + ' 下新建子页'}
                  title="新建子页"
                  onClick={() => props.add(page)}
                >
                  <PlusOutlined />
                </button>
              </div>
              {expanded && render(page.id, [...ancestors, page.id])}
            </React.Fragment>
          );
        })}
        {rows.length > limit && (
          <Button
            size="small"
            type="link"
            onClick={() => setLimits({ ...limits, [parent]: limit + 60 })}
          >
            展开更多（剩余 {rows.length - limit} 页）
          </Button>
        )}
      </>
    );
  };
  return <nav aria-label="多级页面">{render('', [])}</nav>;
}
