import React from 'react';
import { ContextManager } from '../references/ContextManager';
import { NO_REFERENCES } from '../references/referenceDrafts';
import { taskPrefill } from '../references/addToContext';
import { useStudio } from './StudioContext';

/**
 * 输入框上方的上下文管理器，绑定当前对话草稿范围：
 * 点击芯片在并排副栏回到原文，不切走对话、不动输入框。
 */
export function StudioContextManager({
  baseTokens,
  limitTokens,
}: {
  baseTokens?: number;
  limitTokens?: number;
}) {
  const studio = useStudio();
  const scope = studio?.referenceScope;
  if (!studio?.references || !scope) return null;
  return (
    <ContextManager
      items={studio.references.drafts[scope] ?? NO_REFERENCES}
      baseTokens={baseTokens}
      limitTokens={limitTokens}
      onTask={
        studio.readOnly
          ? undefined
          : () =>
              studio.newTask(
                'task',
                taskPrefill(
                  studio.references.list(scope).map((item) => item.ref),
                ),
              )
      }
      onChange={(next) => studio.references.replace(scope, next)}
      onOpen={({ ref }) => {
        if (ref.resourceType === 'directory') {
          studio.setDirectory({ path: ref.stableId, rootId: ref.rootId });
          studio.setFilesOpen(true);
        } else studio.openSide({ path: ref.stableId, ref });
      }}
    />
  );
}
