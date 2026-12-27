import type { AgentFolder, WorkspaceAgentDto } from '@/services/platform/api';

export interface FolderNode {
  folder: AgentFolder;
  children: FolderNode[];
  members: WorkspaceAgentDto[];
  count: number;
  depth: number;
}

// Keep the API's sort order and the sidebar's pinned order. Flatten iteratively so
// even deep trees render as sibling rows and never recurse through React.
export function directoryTree(folders: AgentFolder[], agents: WorkspaceAgentDto[]) {
  const index = new Map<string, FolderNode>();
  for (const folder of folders) {
    index.set(folder.id, { folder, children: [], members: [], count: 0, depth: 0 });
  }
  const roots: FolderNode[] = [];
  for (const node of index.values()) {
    const parent = index.get(node.folder.parentId ?? '');
    (parent?.children ?? roots).push(node);
  }
  const ordered: FolderNode[] = [];
  const pending = roots.reverse();
  while (pending.length) {
    const node = pending.pop()!;
    ordered.push(node);
    for (let i = node.children.length - 1; i >= 0; i--) {
      const child = node.children[i];
      child.depth = node.depth + 1;
      pending.push(child);
    }
  }
  const ungrouped: WorkspaceAgentDto[] = [];
  for (const agent of agents) {
    const parent = index.get(agent.folderId ?? '');
    (parent?.members ?? ungrouped).push(agent);
  }
  for (let i = ordered.length - 1; i >= 0; i--) {
    const node = ordered[i];
    node.count = node.children.reduce((sum, child) => sum + child.count, node.members.length);
  }
  return { ordered, ungrouped, index };
}

// The destination picker needs full paths to distinguish identical leaf names.
// A subtree is contiguous in preorder, so omit it in one pass.
export function folderOptions(ordered: FolderNode[], excludeId?: string) {
  const options: { label: string; value: string }[] = [];
  const path: string[] = [];
  let skipBelow = Infinity;
  for (const { folder, depth } of ordered) {
    if (depth > skipBelow) continue;
    if (folder.id === excludeId) {
      skipBelow = depth;
      continue;
    }
    skipBelow = Infinity;
    path.length = depth;
    path.push(folder.name);
    options.push({ label: path.join(' / '), value: folder.id });
  }
  return options;
}
