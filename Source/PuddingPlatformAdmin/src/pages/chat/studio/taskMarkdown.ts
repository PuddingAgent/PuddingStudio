export type Mention = { id: string; name: string; start: number };
type Range = { start: number; end: number };
export type Format =
  | 'heading'
  | 'bold'
  | 'italic'
  | 'strike'
  | 'code'
  | 'quote'
  | 'link'
  | 'list'
  | 'ordered'
  | 'check'
  | 'mention';

function prose(text: string, at: number) {
  const prefix = text.slice(0, at);
  if (/[\w.+@/\\-]$/.test(prefix)) return false;
  let fence = '';
  let span = '';
  const lines = prefix.split('\n');
  for (const line of lines) {
    const mark = /^\s*(?:>\s*)*(`{3,}|~{3,})/.exec(line)?.[1];
    if (fence) {
      if (mark?.startsWith(fence) && line.trimEnd().endsWith(mark)) fence = '';
    } else if (mark) {
      fence = mark;
      span = '';
    } else {
      if (!line.trim()) span = '';
      for (const token of line.matchAll(/\\.|`+/g)) {
        if (token[0][0] === '`')
          span = span === token[0] ? '' : span || token[0];
      }
    }
  }
  const line = lines[lines.length - 1];
  return (
    !fence &&
    !span &&
    !/^(?: {4}|\t)|\]\([^)]*$|(?:https?:\/\/|mailto:)\S*$/i.test(line)
  );
}

export function mentionQuery(text: string, caret: number) {
  const start = text.lastIndexOf('@', caret - 1);
  if (start < 0 || start >= caret) return;
  const query = text.slice(start + 1, caret);
  if (/^[\p{L}\p{N}_.-]{0,64}$/u.test(query) && prose(text, start))
    return { start, end: caret, query: query.toLowerCase() };
  return undefined;
}

// Only a selection from the picker can carry an invitation. Text alone never grants one.
export function keepMention(
  before: string,
  after: string,
  selected?: Mention,
): Mention | undefined {
  if (!selected) return;
  const token = '@' + selected.name;
  const start = selected.start;
  const end = start + token.length;
  const offset = after.length - before.length;
  const next = after.startsWith(before.slice(0, end))
    ? start
    : after.endsWith(before.slice(start))
      ? start + offset
      : -1;
  if (
    next < 0 ||
    !after.startsWith(token, next) ||
    !prose(after, next) ||
    /^[\p{L}\p{N}_-]/u.test(after.slice(next + token.length))
  )
    return;
  return { ...selected, start: next };
}

export function editMarkdown(text: string, range: Range, action: Format) {
  let { start, end } = range;
  const selection = text.slice(start, end);
  let insert = '';
  let left = 0;
  let right = 0;
  if (action === 'mention') {
    insert = /[\w.+@/\\-]$/.test(text.slice(0, start)) ? ' @' : '@';
    left = right = insert.length;
  } else if (
    ['heading', 'quote', 'list', 'ordered', 'check'].includes(action)
  ) {
    start = text.lastIndexOf('\n', start - 1) + 1;
    const marker =
      action === 'heading'
        ? '## '
        : action === 'quote'
          ? '> '
          : action === 'check'
            ? '- [ ] '
            : action === 'ordered'
              ? '1. '
              : '- ';
    insert = text
      .slice(start, end)
      .split('\n')
      .map((line, i) => (action === 'ordered' ? i + 1 + '. ' : marker) + line)
      .join('\n');
    left = selection ? marker.length : insert.length;
    right = insert.length;
  } else if (action === 'link') {
    insert = '[' + (selection || '链接文字') + '](https://)';
    left = selection ? insert.length - 9 : 1;
    right = selection ? insert.length - 1 : 5;
  } else {
    const mark =
      action === 'bold'
        ? '**'
        : action === 'italic'
          ? '*'
          : action === 'strike'
            ? '~~'
            : '`';
    if (action === 'code' && selection.includes('\n')) {
      const block = '```';
      insert = block + '\n' + selection + '\n' + block;
      left = 4;
    } else if (
      selection &&
      text.slice(0, start).endsWith(mark) &&
      text.slice(end).startsWith(mark)
    ) {
      start -= mark.length;
      end += mark.length;
      insert = selection;
    } else {
      insert = mark + selection + mark;
      left = mark.length;
    }
    right = left + selection.length;
  }
  return {
    value: text.slice(0, start) + insert + text.slice(end),
    start: start + left,
    end: start + right,
  };
}
