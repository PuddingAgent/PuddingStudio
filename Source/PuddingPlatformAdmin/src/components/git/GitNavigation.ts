import { createContext } from 'react';
import type { GitDiffPageRequest, OpenDiff } from './gitApi';

export type Section = 'changes' | 'history' | 'branches' | 'trees' | 'github';
export type ConsoleMemory = {
  rootId?: string;
  worktreeId?: string;
  section?: Section;
  tree?: boolean;
  filter?: string;
  historyFilter?: string;
  historyBranch?: string;
  historyFrom?: string;
  expanded?: string;
  historyCount?: number;
  manifestCount?: number;
  collapsed?: string[];
  scroll?: number;
  base?: string;
  compare?: string;
  selected?: GitDiffPageRequest;
};
export type GitNavigation = {
  open: OpenDiff;
  showFile: (target: GitDiffPageRequest) => void;
  quote?: (target: GitDiffPageRequest, patch: string) => void;
  refresh: () => void;
  readOnly?: boolean;
  revision: number;
};
export const GitNavigationContext = createContext<GitNavigation | null>(null);
