import {
  acceptCompletion,
  autocompletion,
  closeCompletion,
  type Completion,
  type CompletionContext,
  pickedCompletion,
  syntaxTree,
  type Extension,
  Prec,
  EditorView,
  keymap,
} from './codeMirror';

import type { MentionCandidate, TaskRefCandidate } from './editorTypes';

type Options = {
  mentions?: MentionCandidate[];
  taskRefs?: TaskRefCandidate[];
  chooseImage: () => void;
  onMention?: (candidate: MentionCandidate, start: number) => void;
};

const markers = { bold: '**', italic: '*', strike: '~~' };
const prefixes = { heading: '## ', quote: '> ', check: '- [ ] ' };
const blocks = {
  flowchart: '```mermaid\nflowchart LR\n  A[开始] --> B[完成]\n```',
  sequence:
    '```mermaid\nsequenceDiagram\n  用户->>助手: 提问\n  助手-->>用户: 回答\n```',
  state:
    '```mermaid\nstateDiagram-v2\n  [*] --> 待办\n  待办 --> 完成\n  完成 --> [*]\n```',
  table:
    '| 列一 | 列二 | 列三 |\n| --- | --- | --- |\n|   |   |   |\n|   |   |   |',
  callout: '> [!NOTE]\n> 在这里输入提示',
};
export type EditorAction =
  | keyof typeof markers
  | keyof typeof prefixes
  | keyof typeof blocks
  | 'code'
  | 'link';

const commands: [EditorAction | 'image', string, string][] = [
  ['flowchart', '流程图', 'Mermaid flowchart'],
  ['sequence', '时序图', 'Mermaid sequence'],
  ['state', '状态图', 'Mermaid state'],
  ['table', '3×3 表格', 'table'],
  ['code', '代码块', 'code'],
  ['check', '任务清单', 'checklist'],
  ['callout', '提示框', 'callout'],
  ['image', '上传本地图片', 'image'],
];

function replace(
  view: EditorView,
  from: number,
  to: number,
  insert: string,
  completion?: Completion,
  start = insert.length,
  end = start,
) {
  view.dispatch({
    changes: { from, to, insert },
    selection: { anchor: from + start, head: from + end },
    userEvent: completion ? 'input.complete' : 'input',
    annotations: completion && pickedCompletion.of(completion),
    scrollIntoView: true,
  });
}

// Toolbar and slash templates use a single transaction so undo restores the selection.
function format(
  view: EditorView,
  action: EditorAction,
  from: number,
  to: number,
  completion?: Completion,
) {
  const { doc } = view.state;
  const selected = completion ? '' : doc.sliceString(from, to);
  const line = doc.lineAt(from);
  if (action === 'bold' || action === 'italic' || action === 'strike') {
    const mark = markers[action];
    const n = mark.length;
    if (
      selected &&
      doc.sliceString(Math.max(0, from - n), from) === mark &&
      doc.sliceString(to, to + n) === mark
    ) {
      replace(view, from - n, to + n, selected, undefined, 0, selected.length);
    } else {
      replace(
        view,
        from,
        to,
        mark + selected + mark,
        undefined,
        n,
        n + selected.length,
      );
    }
    return;
  }
  if (action === 'link') {
    const label = selected || '链接文字';
    const url = label.length + 3;
    replace(
      view,
      from,
      to,
      '[' + label + '](https://)',
      undefined,
      selected ? url : 1,
      selected ? url + 8 : 1 + label.length,
    );
    return;
  }
  if (
    action === 'heading' ||
    action === 'quote' ||
    (action === 'check' && !completion)
  ) {
    const prefix = prefixes[action];
    const text = doc.sliceString(line.from, to).replace(/^(?!$)/gm, prefix);
    const insert = text || prefix;
    replace(
      view,
      line.from,
      to,
      insert,
      undefined,
      selected ? from - line.from + prefix.length : insert.length,
      insert.length,
    );
    return;
  }
  // Fenced blocks need their own lines, including when "/" follows prose.
  const before = from > line.from ? '\n\n' : '';
  const after = to < doc.lineAt(to).to ? '\n\n' : '\n';
  if (action === 'code') {
    const fence = '`'.repeat(
      Math.max(3, ...(selected.match(/`+/g) ?? []).map((s) => s.length + 1)),
    );
    const start = before.length + fence.length + 1;
    replace(
      view,
      from,
      to,
      before + fence + '\n' + selected + '\n' + fence + after,
      completion,
      start,
      start + selected.length,
    );
  } else {
    const text =
      before + (action === 'check' ? prefixes.check : blocks[action]);
    replace(view, from, to, text + after, completion, text.length);
  }
}

export function runEditorAction(view: EditorView, action: EditorAction) {
  if (view.state.readOnly || view.compositionStarted) return;
  const { from, to } = view.state.selection.main;
  format(view, action, from, to);
  view.focus();
}

type Suggestion = Completion & { agent?: MentionCandidate; status?: string };

function renderBadge({ agent, status }: Suggestion) {
  const badge = document.createElement('span');
  if (agent) {
    badge.className = 'pm-avatar';
    if (agent.online !== undefined) {
      badge.dataset.online = String(agent.online);
      badge.title = agent.online ? '在线' : '离线';
    }
    // Private avatar endpoints need authorization. Accept resolved blobs or initials.
    const avatar = agent.avatar;
    const initial = Array.from(agent.name)[0] || '@';
    if (avatar?.startsWith('blob:')) {
      const image = document.createElement('img');
      image.alt = '';
      image.onerror = () => {
        badge.textContent = initial;
      };
      image.src = avatar;
      badge.append(image);
    } else {
      badge.textContent =
        avatar && /\p{Extended_Pictographic}/u.test(avatar) ? avatar : initial;
    }
  } else if (status) {
    badge.className = 'pm-task-status';
    badge.textContent = status;
  } else {
    return null;
  }
  return badge;
}

function suggestions(context: CompletionContext, getOptions: () => Options) {
  const { state } = context;
  if (
    state.readOnly ||
    context.view?.compositionStarted ||
    !state.selection.main.empty
  )
    return null;
  const match = context.matchBefore(/[/@#][\p{L}\p{N}_.-]*$/u);
  if (!match) return null;
  const { from, text } = match;
  const trigger = text[0];
  const prefix = state.sliceDoc(state.doc.lineAt(from).from, from);
  if (trigger === '/' ? /\S$/.test(prefix) : /[\w.+@#/\\-]$/.test(prefix))
    return null;
  for (
    let node = syntaxTree(state).resolve(from, 1);
    node.parent;
    node = node.parent
  ) {
    if (
      /^(FencedCode|CodeBlock|InlineCode|Link|Image|Autolink|URL|HTMLTag|HTMLBlock)$/.test(
        node.name,
      )
    )
      return null;
  }
  // Unclosed spans and link destinations may still be plain text to the parser.
  if (
    /\]\([^)]*$|(?:https?:\/\/|mailto:)\S*$/i.test(prefix) ||
    (prefix.match(/`+/g)?.length ?? 0) % 2
  )
    return null;
  const query = text.slice(1).toLowerCase();
  const matches = (label: string) => label.toLowerCase().includes(query);
  const suffix = /^\s/.test(state.sliceDoc(context.pos, context.pos + 1))
    ? ''
    : ' ';
  const options: Suggestion[] = [];
  if (trigger === '/') {
    for (const [action, label, detail] of commands) {
      if (!matches(label + ' ' + detail)) continue;
      options.push({
        label,
        detail,
        apply(view, item, start, end) {
          if (action === 'image') {
            replace(view, start, end, '', item);
            getOptions().chooseImage();
          } else {
            format(view, action, start, end, item);
          }
        },
      });
    }
  } else if (trigger === '@') {
    for (const agent of getOptions().mentions ?? []) {
      if (!matches(agent.name + ' ' + agent.id)) continue;
      const token = '@' + agent.name + suffix;
      options.push({
        label: agent.id,
        displayLabel: '@' + agent.name,
        detail: agent.model,
        agent,
        apply(view, item, start, end) {
          replace(view, start, end, token, item);
          if (view.state.sliceDoc(start, start + token.length) === token)
            getOptions().onMention?.(agent, start);
        },
      });
    }
  } else {
    for (const task of getOptions().taskRefs ?? []) {
      const label = '#' + task.number.replace(/^#/, '');
      if (matches(label + ' ' + task.title))
        options.push({
          label,
          detail: task.title,
          status: task.status,
          apply: label + suffix,
        });
    }
  }
  return options.length ? { from, options, filter: false as const } : null;
}

export function editorCompletions(getOptions: () => Options): Extension {
  return [
    autocompletion({
      override: [(context) => suggestions(context, getOptions)],
      icons: false,
      tooltipClass: () => 'pm-completions',
      addToOptions: [{ position: 30, render: renderBadge }],
      interactionDelay: 0,
      activateOnTypingDelay: 40,
    }),
    // The IME owns the arrow keys and Enter until the text is committed.
    EditorView.domEventHandlers({
      compositionstart(_event, view) {
        closeCompletion(view);
      },
    }),
    Prec.highest(keymap.of([{ key: 'Tab', run: acceptCompletion }])),
  ];
}
