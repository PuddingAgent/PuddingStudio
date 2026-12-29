import React, { useContext } from 'react';
import { DiffContent } from './DiffView';
import { GitNavigationContext } from './GitNavigation';
import { GitRead, Notice } from './GitRead';
import {
  type Comparison,
  deliveries,
  type GitDiffPageRequest,
  gitUrl,
  type OpenDiff,
  type Review,
} from './gitApi';
import { filePatches } from './patch';
import './git.less';

export type DiffProps = {
  target: GitDiffPageRequest;
  onOpen: OpenDiff;
  onPin?: () => void;
  onBack?: () => void;
  onPopOut?: () => void;
};

function reviewUrl(
  rootId: string,
  { workspaceId, taskId, delivery, previous }: Review,
) {
  return gitUrl(
    { workspaceId, rootId },
    deliveries(taskId) +
      '/' +
      encodeURIComponent(delivery.deliveryId) +
      '/diff',
    { previousDeliveryId: previous?.deliveryId },
  );
}

export default function GitDiffTabView(props: DiffProps) {
  const { target } = props;
  const { mode, baseCommit, headCommit, path, rootId, review } = target;
  const navigation = useContext(GitNavigationContext);
  const frozen = mode === 'delivery';
  const url = frozen
    ? review && reviewUrl(rootId, review)
    : gitUrl(target, 'diff', {
        kind: mode,
        from: mode === 'range' ? baseCommit : undefined,
        to: mode === 'range' || mode === 'commit' ? headCommit : undefined,
        path,
      });
  if (!url) return null;
  return (
    <div className="ps-git git-detail">
      <GitRead<Comparison>
        key={frozen ? url : navigation?.revision}
        url={url}
        onBack={props.onBack}
      >
        {({ data }, retry) => {
          const index = data.files.indexOf(path);
          if (
            frozen &&
            (!review ||
              data.kind !==
                (review.previous ? 'delivery-comparison' : 'delivery') ||
              data.headCommit !== review.delivery.headCommit ||
              data.baseCommit !==
                (review.previous?.headCommit ?? review.delivery.baseCommit) ||
              index < 0)
          )
            return (
              <Notice retry={retry}>
                无法核对本轮交付版本，请刷新交付列表。
              </Notice>
            );
          if (
            !frozen &&
            (data.kind !== mode ||
              (data.files.length > 0 &&
                (index !== 0 || data.files.length !== 1)) ||
              (headCommit && headCommit !== data.headCommit) ||
              (mode === 'range' && baseCommit !== data.baseCommit))
          )
            return (
              <Notice retry={retry}>文件或版本已变化，请重新选择。</Notice>
            );
          return (
            <DiffContent
              {...props}
              diff={data}
              index={index}
              patch={frozen ? filePatches(data)[index] : data.patch}
            />
          );
        }}
      </GitRead>
    </div>
  );
}
