import { request } from '@umijs/max';
import { taskPosts } from './taskPosts';

jest.mock('@umijs/max', () => ({ request: jest.fn() }));

it('向智能体发讨论消息时保留原文中的缩进、空行和行尾空格', async () => {
  const content = '    @助手 请核对\n\n```text\n  示例\n```  ';
  await taskPosts('default', 'task').publish({ content, mention: { id: 'agent' } });

  const { data } = (request as jest.Mock).mock.calls[0][1];
  expect(data.get('content')).toBe(content);
  expect(data.get('mention')).toBe('agent');
});
