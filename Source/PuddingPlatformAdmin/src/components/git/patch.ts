import { parsePatch } from 'diff';
import type { Comparison } from './gitApi';

// The server sends one --no-renames patch and its ordered manifest, not the two blobs.
// Resolve file boundaries before interpreting any hunk or review anchor.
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

// Only real source lines have coordinates. Both models receive the same separator,
// so Monaco can align disjoint hunks without manufacturing source lines in between.
export function patchModel(hunks: Fragment[], side: keyof Fragment) {
  const lines: string[] = [];
  const numbers: (number | undefined)[] = [];
  for (const [i, hunk] of hunks.entries()) {
    if (i) {
      lines.push(
        '⋯  −' + hunk.original.start + '   +' + hunk.modified.start + '  ⋯',
      );
      numbers.push(undefined);
    }
    const part = hunk[side];
    part.lines.forEach((text, j) => {
      lines.push(text);
      numbers.push(part.start + j);
    });
  }
  return { text: lines.join('\n'), numbers };
}

export function anchorFor(
  numbers: (number | undefined)[],
  side: keyof Fragment,
  first: number,
  last: number,
): Anchor | undefined {
  const start = numbers[first - 1],
    end = numbers[last - 1];
  if (
    !start ||
    !end ||
    last < first ||
    numbers.slice(first - 1, last).includes(undefined)
  )
    return;
  return { side, start, end };
}
