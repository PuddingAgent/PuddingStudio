import type { RefObject } from 'react';
import type { ConsoleMemory } from './GitNavigation';
import type { OpenDiff, Scope, Target } from './gitApi';

export type ConsoleProps = Scope & {
  task?: Target;
  readOnly?: boolean;
  agentName?: (id: string) => string;
  onOpen?: OpenDiff;
  onPopOut?: OpenDiff;
  memory?: RefObject<ConsoleMemory>;
};
export type ListProps = {
  scope: Scope & { rootId: string };
  memory: ConsoleMemory;
  update: (change: Partial<ConsoleMemory>) => void;
  open: OpenDiff;
};
