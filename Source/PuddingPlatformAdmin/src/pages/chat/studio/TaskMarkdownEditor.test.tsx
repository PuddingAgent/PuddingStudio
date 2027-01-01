import * as React from 'react';
import { useState } from 'react';
import { render, screen, fireEvent, waitFor } from '@testing-library/react';
import { TaskMarkdownEditor } from './TaskMarkdownEditor';
import { editMarkdown, keepMention, mentionQuery } from './taskMarkdown';
import { discussionApi } from './discussionApi';
import { request } from '@umijs/max';
type Mention = import('./taskMarkdown').Mention;
type Studio = import('./StudioContext').Studio;
jest.mock('@umijs/max', () => ({ request: jest.fn() }));
jest.mock('./NodeConversation', () => ({
  Body: ({ text }: { text: string }) => <article>{text}</article>,
}));
jest.mock('../components/ProfileAvatar', () => ({ ProfileAvatar: () => null }));

const roster = [
  ['鲸鲸', undefined],
  ['Codex 助手', 'codex'],
  ['Codex助手2', 'codex'],
  ['反重力 助手', 'antigravity'],
  ['DSH 助手', 'dsh'],
] as const;
const agents = [...roster, ['已停用', 'dsh']].map(
  ([displayName, cliDriver], i) => ({
    displayName,
    cliDriver,
    agentId: 'agent' + i,
    mainSessionId: 'session' + i,
    isEnabled: i < roster.length,
  }),
);
const studio = { agents, workspaceId: 'ws' } as unknown as Studio;
function Harness({ send }: { send?: () => void }) {
  const [text, setText] = useState('');
  const [target, select] = useState<Mention>();
  return (
    <>
      <TaskMarkdownEditor
        studio={studio}
        label="讨论"
        value={text}
        onSubmit={send}
        mention={target}
        onChange={(value, choice) => {
          setText(value);
          select(choice);
        }}
      />
      <output>{target?.id}</output>
    </>
  );
}
describe('任务 Markdown 编辑', () => {
  it.each(['paste', 'drop', 'pick'])('用 %s 在选区插入图片并实时预览', async mode => {
    (request as jest.Mock).mockResolvedValueOnce({ artifactId: 'vision-' + 'c'.repeat(32) });
    render(<Harness send={jest.fn()} />);
    const area = screen.getByLabelText('讨论') as HTMLTextAreaElement;
    fireEvent.change(area, { target: { value: '前面插图后面' } });
    area.setSelectionRange(2, 4);
    const files = [new File(['shot'], 'shot.png', { type: 'image/png' })];
    if (mode === 'paste') fireEvent.paste(area, { clipboardData: { files } });
    if (mode === 'drop') fireEvent.drop(area, { dataTransfer: { files } });
    if (mode === 'pick') {
      const picker = document.querySelector('input[type=file]')!;
      const open = jest.spyOn(picker as HTMLInputElement, 'click');
      fireEvent.click(screen.getByRole('button', { name: '插入图片' }));
      expect(open).toHaveBeenCalled();
      fireEvent.change(picker, { target: { files } });
    }
    const link = '/api/workspaces/ws/vision-artifacts/vision-' + 'c'.repeat(32);
    await waitFor(() => expect(area.value).toBe('前面\n\n![图片](' + link + ')\n\n后面'));
    expect(screen.getByRole('article').textContent).toBe(area.value);
    expect(request).toHaveBeenCalledWith('/api/workspaces/ws/vision-artifacts', expect.objectContaining({ method: 'POST' }));
  });

  it('上传失败保留草稿，可以重试，上传中不会误发', async () => {
    const send = jest.fn();
    (request as jest.Mock).mockRejectedValueOnce(new Error()).mockResolvedValueOnce({ artifactId: 'vision-' + 'd'.repeat(32) });
    render(<Harness send={send} />);
    const area = screen.getByLabelText('讨论') as HTMLTextAreaElement;
    fireEvent.change(area, { target: { value: '保留' } });
    fireEvent.paste(area, { clipboardData: { files: [new File(['shot'], 'shot.png', { type: 'image/png' })] } });
    fireEvent.keyDown(area, { key: 'Enter', ctrlKey: true });
    expect(send).not.toHaveBeenCalled();
    const retry = await screen.findByText('重试');
    expect(area.value).toMatch(/^保留\n\n!\[上传中\.\.\.\]\(uploading:\/\//);
    expect(area.readOnly).toBe(false);
    fireEvent.change(area, { target: { value: area.value + '继续输入' } });
    fireEvent.keyDown(area, { key: 'Enter', ctrlKey: true });
    expect(send).not.toHaveBeenCalled();
    fireEvent.click(retry);
    await waitFor(() => expect(area.value).toContain('vision-' + 'd'.repeat(32)));
    expect(area.value).toContain('继续输入');
  });

  it('围绕选区加粗，预览和返回编写保留正文', () => {
    render(<Harness />);
    const area = screen.getByLabelText('讨论') as HTMLTextAreaElement;
    fireEvent.change(area, { target: { value: '核对说明' } });
    area.setSelectionRange(2, 4);
    fireEvent.click(screen.getByTitle('粗体 (Ctrl+B)'));
    expect(area.value).toBe('核对**说明**');
    fireEvent.click(screen.getByText('预览'));
    expect(screen.getByRole('article').textContent).toBe(area.value);
    fireEvent.click(screen.getByText('编写'));
    expect(area.value).toBe('核对**说明**');
  });
  it('行内选人保留后文，中文输入法回车不发送，删除提及同步移除邀请', () => {
    const send = jest.fn();
    render(<Harness send={send} />);
    const area = screen.getByLabelText('讨论') as HTMLTextAreaElement;
    fireEvent.change(area, { target: { value: '请核对费用' } });
    area.setSelectionRange(1, 1);
    fireEvent.click(screen.getByTitle('提及智能体'));
    expect(screen.getAllByRole('option')).toHaveLength(roster.length);
    fireEvent.keyDown(area, { key: 'ArrowDown' });
    fireEvent.keyDown(area, { key: 'Enter' });
    expect(area.value).toBe('请@Codex 助手 核对费用');
    expect(screen.getByRole('status').textContent).toBe('agent1');
    fireEvent.compositionStart(area);
    fireEvent.keyDown(area, { key: 'Enter', ctrlKey: true });
    expect(send).not.toHaveBeenCalled();
    fireEvent.compositionEnd(area);
    fireEvent.change(area, { target: { value: '请核对费用' } });
    expect(screen.getByRole('status').textContent).toBe('');
    fireEvent.keyDown(area, { key: 'Enter', ctrlKey: true });
    expect(send).toHaveBeenCalledTimes(1);
  });
  it.each(
    agents.slice(0, roster.length),
  )('选中 @$displayName 后继续输入，保留对应的邀请对象', ({
    displayName,
    agentId,
  }) => {
    render(<Harness send={jest.fn()} />);
    const area = screen.getByLabelText('讨论');
    fireEvent.change(area, { target: { value: '@' } });
    fireEvent.click(screen.getByRole('option', { name: displayName }));
    const content = '@' + displayName + ' 请在这里回复一条消息。';
    fireEvent.change(area, { target: { value: content } });
    expect(screen.getByRole('status').textContent).toBe(agentId);
  });
  it('按 Esc 退出候选，手写名字不会自动邀请', () => {
    render(<Harness send={jest.fn()} />);
    const area = screen.getByLabelText('讨论');
    fireEvent.change(area, { target: { value: '@鲸鲸' } });
    expect(screen.getByRole('option')).toBeTruthy();
    fireEvent.keyDown(area, { key: 'Escape' });
    expect(screen.queryByRole('option')).toBeNull();
    expect(screen.getByRole('status').textContent).toBe('');
  });
  it('说明中的提及只写正文', () => {
    render(<Harness />);
    const area = screen.getByLabelText('讨论') as HTMLTextAreaElement;
    fireEvent.change(area, { target: { value: '请 @鲸' } });
    fireEvent.click(screen.getByRole('option'));
    expect(area.value).toBe('请 @鲸鲸 ');
    expect(screen.getByRole('status').textContent).toBe('');
  });
  it.each([
    'a@b',
    '`@a',
    '```ts\n@a',
    '~~~\n@a',
    '\\@a',
    '[链接](https://site/@a',
    '    @a',
  ])('忽略非正文 %s', (text) => {
    expect(mentionQuery(text, text.length)).toBeUndefined();
  });
  it('编辑前文会移动选择位置，变成代码或更名后不再通知', () => {
    const choice = { id: 'id', name: '鲸鲸', start: 0 };
    expect(keepMention('@鲸鲸 ', '请 @鲸鲸 ', choice)?.start).toBe(2);
    expect(keepMention('@鲸鲸 ', '`@鲸鲸 ', choice)).toBeUndefined();
    expect(keepMention('@鲸鲸 ', '@鲸鲸2 ', choice)).toBeUndefined();
    expect(editMarkdown('一\n二', { start: 0, end: 3 }, 'check').value).toBe(
      '- [ ] 一\n- [ ] 二',
    );
  });
  it('提交仅传有效选择，不从手写文本推导收件人', () => {
    const api = discussionApi('ws', 't');
    const mention = { id: 'id', name: '鲸鲸', start: 0 };
    api.publish({ content: '@鲸鲸 你好', mention });
    api.publish({ content: '你好', mention });
    api.publish({ content: '@鲸鲸 你好' });
    const sent = (request as jest.Mock).mock.calls
      .slice(-3)
      .map(([, opt]) => opt.data.get('mention'));
    expect(sent).toEqual(['id', null, null]);
  });
});
