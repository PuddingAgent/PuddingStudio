// Task metadata describes scheduling, not a grant to reveal a local directory.
// Only the scoped Git response supplies physical paths for display and copying.
export function worktreeName(path?: string | null) {
  return (
    path
      ?.split(/[/\\]/)
      .filter(Boolean)
      .pop()
      ?.replace(/^[a-z]:$/i, '') || '项目目录'
  );
}
