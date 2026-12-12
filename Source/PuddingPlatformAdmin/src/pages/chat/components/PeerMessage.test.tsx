import { render, screen } from '@testing-library/react';
import * as React from 'react';
import { buildMessageBlocks } from '../types';
import MessageRow from './MessageRow';

type ChatTurn = import('../types').ChatTurn;

jest.mock('./MessageItem', () => ({ markdownText }: { markdownText: string }) => <span>{markdownText}</span>);
jest.mock('./AgentMessageBubble', () => (props: { agentName: string; content: string }) =>
  <div data-testid="answer">{props.agentName} {props.content}</div>);

function inbound(id: string, messageType: string, content: string): ChatTurn {
  return {
    turnId: id,
    userMessage: { id, text: '', timestamp: 1000, status: 'success' },
    assistant: {
      id: id + '-assistant', status: 'success', timelineItems: [], isStreaming: false,
      answerMarkdown: '', renderMode: 'inbound',
      quotedMessage: {
        sourceKind: 'agent', sourceId: 'peer', sourceName: '反重力助手', createdAt: 1000, messageType, content,
      },
    },
  };
}

it('renders a receipt, a peer reply and a distinct answer with its own trace even on a shared turn', () => {
  const receipt = inbound('fabric-receipt:1', 'agent_message', '已收到消息，已加入处理队列。');
  const reply = inbound('turn-2', 'agent_reply', '确认码 735');
  reply.assistant.answerMarkdown = '已核对。';
  reply.assistant.processMessageId = 'answer-2';
  const blocks = buildMessageBlocks([receipt, reply], '鲸鲸');
  expect(blocks).toHaveLength(3);
  expect(blocks.map(b => b.processMessageId)).toEqual([undefined, undefined, 'answer-2']);
  expect(blocks[2].groupedWithPrevious).toBeFalsy();
  expect(blocks[2].quotedMessage).toBeUndefined();
  render(<>{blocks.map(block =>
    <MessageRow key={block.id} block={block} formatTime={() => '刚刚'} />)}</>);
  expect(screen.getByTestId('peer-receipt').textContent).toContain('反重力助手 已收到消息');
  expect(screen.getByTestId('peer-message').textContent).toContain('反重力助手回信刚刚确认码 735');
  expect(screen.getByTestId('answer').textContent).toContain('鲸鲸 已核对。');
});

it('keeps the local header even when the other assistant has the same name', () => {
  const reply = inbound('input', 'agent_reply', '已确认');
  const answer = inbound('answer', 'agent_reply', '');
  answer.assistant.quotedMessage = undefined;
  answer.assistant.answerMarkdown = '核对完成';
  expect(buildMessageBlocks([reply, answer], '反重力助手')[1].groupedWithPrevious).toBeFalsy();
});
