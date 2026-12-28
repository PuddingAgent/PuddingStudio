import { parsePatch } from 'diff';
import type { Comparison } from './gitApi';

// The server sends one --no-renames patch and its ordered manifest, not the two blobs.
// Keep hunks separate: joining them would create fictitious line numbers across gaps.
export function filePatches(diff: Comparison) {
  const blocks = diff.patch.split(/^(?=diff --git )/m);
  if (blocks.length !== diff.files.length && !diff.truncated) return [];
  return blocks;
}

export type Side = { start: number; lines: string[] };
export type Fragment = { original: Side; modified: Side };
export type Anchor = {
  side: 'original' | 'modified';
  start: number;
  end: number;
};

export function fragments(patch: string): Fragment[] {
  try {
    const parsed = parsePatch(patch);
    if (parsed.length !== 1) return [];
    return parsed[0].hunks.map((hunk) => {
      const original: Side = { start: hunk.oldStart, lines: [] };
      const modified: Side = { start: hunk.newStart, lines: [] };
      for (const line of hunk.lines) {
        if (line.startsWith('\\')) continue;
        const text = line.slice(1).replace(/\r$/, '');
        if (!line.startsWith('+')) original.lines.push(text);
        if (!line.startsWith('-')) modified.lines.push(text);
      }
      return { original, modified };
    });
  } catch {
    // A capped or redacted hunk may be incomplete. Never annotate guessed line numbers.
    return [];
  }
}
