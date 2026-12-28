import { Alert, Button, Select } from 'antd';
import React, { useMemo, useState } from 'react';
import { Notice, PhysicalPath } from './GitRead';
import type { Comparison, Review } from './gitApi';
import { LineNotes } from './LineNotes';
import { MonacoDiff } from './MonacoDiff';
import { type Anchor, type Fragment, filePatches, fragments } from './patch';

export function DiffView({
  diff,
  review,
  retry,
}: {
  diff: Comparison;
  review?: Review;
  retry: () => void;
}) {
  const [index, select] = useState(0);
  const blocks = useMemo(() => filePatches(diff), [diff]);
  const path = diff.files[index];
  const patch = blocks[index];
  return (
    <>
      {diff.truncated && (
        <Alert
          type="warning"
          showIcon
          message="改动过大，仅返回部分内容。请缩小比较范围或在本机核对完整文件。"
          action={
            <Button size="small" onClick={retry}>
              重试
            </Button>
          }
        />
      )}
      {(diff.headCommit || diff.baseCommit) && (
        <div className="ps-git-row">
          {diff.baseCommit && (
            <span>
              基准 <code>{diff.baseCommit.slice(0, 8)}</code>
            </span>
          )}
          {diff.headCommit && (
            <span>
              提交 <code>{diff.headCommit.slice(0, 8)}</code>
            </span>
          )}
          {diff.files.length} 个文件
        </div>
      )}
      {!path ? (
        <Notice retry={retry}>
          {diff.truncated
            ? '未能读取完整文件列表。'
            : '没有可显示的内容差异，可选择其他版本。'}
        </Notice>
      ) : (
        <>
          {(review || diff.kind === 'commit' || diff.kind === 'range') && (
            <>
              <Select
                aria-label="对比文件"
                showSearch
                optionFilterProp="label"
                value={index}
                onChange={select}
                options={diff.files.map((file, i) => ({
                  label: file,
                  value: i,
                }))}
              />
              <PhysicalPath path={diff.physicalPaths?.[index]} />
            </>
          )}
          {patch ? (
            <FileDiff key={index} {...{ path, patch, review, retry }} />
          ) : (
            <Notice retry={retry}>
              文件为空或缺少完整改动片段，请刷新或选择其他文件。
            </Notice>
          )}
        </>
      )}
    </>
  );
}

function FileDiff({
  path,
  patch,
  review,
  retry,
}: {
  path: string;
  patch: string;
  review?: Review;
  retry: () => void;
}) {
  const hunks = useMemo(() => fragments(patch), [patch]);
  const [index, select] = useState(0);
  const hunk = hunks[index];
  const raw = (
    <details>
      <summary>查看原始改动</summary>
      <pre>{patch}</pre>
    </details>
  );
  if (!hunk)
    return (
      <>
        <Notice retry={retry}>
          {patch.includes('Binary files')
            ? '二进制文件无法并排显示，请在本机查看。'
            : '没有完整的文本片段可供比较，请查看原始改动。'}
        </Notice>
        {raw}
      </>
    );
  return (
    <>
      {hunks.length > 1 && (
        <Select
          aria-label="改动片段"
          value={index}
          onChange={select}
          options={hunks.map((part, i) => ({
            value: i,
            label:
              '片段 ' +
              (i + 1) +
              ' / ' +
              hunks.length +
              ' · 第 ' +
              (part.modified.lines.length
                ? part.modified.start
                : part.original.start) +
              ' 行起',
          }))}
        />
      )}
      <Hunk key={index} {...{ hunk, path, review }} />
      {raw}
    </>
  );
}

function Hunk({
  hunk,
  review,
  path,
}: {
  hunk: Fragment;
  review?: Review;
  path: string;
}) {
  const [anchor, select] = useState<Anchor>();
  const before = review?.previous
    ? '第 ' + review.previous.revision + ' 轮'
    : '改动前';
  const after = review ? '第 ' + review.delivery.revision + ' 轮' : '改动后';
  return (
    <>
      <div className="ps-git-columns">
        <span>
          {before} ·{' '}
          {hunk.original.lines.length
            ? '第 ' + hunk.original.start + ' 行起'
            : '新增片段'}
        </span>
        <span>
          {after} ·{' '}
          {hunk.modified.lines.length
            ? '第 ' + hunk.modified.start + ' 行起'
            : '本段已删除'}
        </span>
      </div>
      <MonacoDiff hunk={hunk} onSelect={select} />
      {review && <LineNotes {...{ path, review, anchor }} />}
    </>
  );
}
