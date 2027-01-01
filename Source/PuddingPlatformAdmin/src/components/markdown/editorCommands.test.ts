import {
  completionStatus,
  currentCompletions,
  startCompletion,
} from '@codemirror/autocomplete';
import { history, undo } from '@codemirror/commands';
import { markdown } from '@codemirror/lang-markdown';
import { EditorView } from '@codemirror/view';
import { fireEvent, waitFor } from '@testing-library/dom';
import { editorCompletions, runEditorAction } from './editorCommands';

const agent = { name: '鲸鲸', id: 'whale', model: '模型一', online: true };
const chooseImage = jest.fn();
const onMention = jest.fn();
let view: EditorView;

function openEditor(doc: string, anchor = doc.length, head = anchor) {
  view = new EditorView({
    doc,
    selection: { anchor, head },
    extensions: [
      markdown(),
      history(),
      editorCompletions(() => ({
        mentions: [agent],
        taskRefs: [{ number: '526_11', title: '统一编辑器', status: '进行中' }],
        chooseImage,
        onMention,
      })),
    ],
  });
}

afterEach(() => {
  view.destroy();
  jest.clearAllMocks();
});

async function suggest(doc: string, cursor = doc.length) {
  openEditor(doc, cursor);
  startCompletion(view);
  await waitFor(() => expect(completionStatus(view.state)).not.toBe('pending'));
  return currentCompletions(view.state);
}

it('排版只修改选区，再次点击取消加粗，清单逐行插入', () => {
  openEditor('一二\n三', 1, 4);
  runEditorAction(view, 'bold');
  expect(view.state.doc.toString()).toBe('一**二\n三**');
  runEditorAction(view, 'bold');
  expect(view.state.doc.toString()).toBe('一二\n三');
  runEditorAction(view, 'check');
  expect(view.state.doc.toString()).toBe('- [ ] 一二\n- [ ] 三');
  undo(view);
  expect(view.state.doc.toString()).toBe('一二\n三');
});

it('围住选区的代码块不会与正文中的围栏冲突', () => {
  openEditor('```内容', 0, 5);
  runEditorAction(view, 'code');
  expect(view.state.doc.toString()).toBe('````\n```内容\n````\n');
});

it('斜杠支持八项命令，上下键和回车插入模板，撤销可还原之前的正文', async () => {
  const options = await suggest('说明 /后文', 4);
  expect(options.map((option) => option.label)).toEqual([
    '流程图',
    '时序图',
    '状态图',
    '3×3 表格',
    '代码块',
    '任务清单',
    '提示框',
    '上传本地图片',
  ]);
  fireEvent.keyDown(view.contentDOM, { key: 'ArrowDown' });
  fireEvent.keyDown(view.contentDOM, { key: 'Enter' });
  expect(view.state.doc.toString()).toContain('```mermaid\nsequenceDiagram');
  expect(view.state.doc.toString()).toMatch(/```\n\n后文$/);
  undo(view);
  expect(view.state.doc.toString()).toBe('说明 /后文');
});

it('按命令名搜索，Tab 确认图片后交给文件选择器', async () => {
  expect(await suggest('/image')).toHaveLength(1);
  fireEvent.keyDown(view.contentDOM, { key: 'Tab' });
  expect(chooseImage).toHaveBeenCalledTimes(1);
  expect(view.state.doc.toString()).toBe('');
});

it('选中智能体后才传递邀请对象和精确起点', async () => {
  const options = await suggest('请@鲸 处理', 3);
  expect(options[0]).toMatchObject({ displayLabel: '@鲸鲸', detail: '模型一' });
  expect(onMention).not.toHaveBeenCalled();
  fireEvent.keyDown(view.contentDOM, { key: 'Enter' });
  expect(onMention).toHaveBeenCalledWith(agent, 1);
  expect(view.state.doc.toString()).toBe('请@鲸鲸 处理');
});

it('中文输入法接手时收起候选，避免回车误选', async () => {
  expect(await suggest('@')).toHaveLength(1);
  fireEvent.compositionStart(view.contentDOM);
  expect(currentCompletions(view.state)).toEqual([]);
  expect(onMention).not.toHaveBeenCalled();
});

it('支持子任务编号和标题补全', async () => {
  const options = await suggest('见 #编辑');
  expect(options[0]).toMatchObject({
    label: '#526_11',
    detail: '统一编辑器',
    status: '进行中',
  });
  fireEvent.keyDown(view.contentDOM, { key: 'Enter' });
  expect(view.state.doc.toString()).toBe('见 #526_11 ');
});

it.each([
  'a@wh',
  '路径/flow',
  '```js\n@',
  '~~~\n#52',
  '`@',
  '    /',
  '[链接](https://example.com/#52',
  '\\@',
])('非正文不显示候选 %s', async (input) => {
  expect(await suggest(input)).toEqual([]);
});
