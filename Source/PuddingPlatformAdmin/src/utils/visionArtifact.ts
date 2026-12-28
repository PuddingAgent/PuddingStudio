export function getVisionArtifactUrl(workspaceId: string, artifactId: string) {
  return `/api/workspaces/${encodeURIComponent(workspaceId)}/vision-artifacts/${encodeURIComponent(artifactId)}`;
}

// Markdown 中也可能直接引用本站图片。只允许向同源、路径完整的取图接口发送令牌。
export function visionArtifactPath(src: string, workspaceId?: string) {
  if (!src.includes('/vision-artifacts/')) return undefined;
  try {
    const url = new URL(src, window.location.href);
    if (url.origin !== window.location.origin) return undefined;
    const match =
      /^\/api\/workspaces\/([^/]+)\/vision-artifacts\/([^/]+)$/.exec(
        url.pathname,
      );
    if (!match) return undefined;
    const workspace = decodeURIComponent(match[1]);
    const artifact = decodeURIComponent(match[2]);
    if (
      /[/\\]/.test(workspace) ||
      /[/\\]/.test(artifact) ||
      (workspaceId !== undefined && workspace !== workspaceId)
    ) {
      return undefined;
    }
    return url.pathname + url.search;
  } catch {
    return undefined;
  }
}
