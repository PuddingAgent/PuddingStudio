import type { AgentConversationView, ConversationMessageView } from './types';

export const isPeerInputId = (id: string) =>
  id.startsWith('fabric-turn-message:') || id.startsWith('cli-dm-');

export const isPeerInput = (message: ConversationMessageView) =>
  message.sourceKind === 'agent' && message.llmRole === 'user' && isPeerInputId(message.messageId);

// A CLI message can be accepted while the previous turn is still writing its
// answer. Pair it with its own output for display, without changing timestamps,
// the canonical cache or pagination order. Notifications have no matching run.
export function orderPeerInputs({ messages, activeRun }: AgentConversationView) {
  const outputIndex = new Map<string, number>();
  const before = new Map<number, ConversationMessageView>();
  const moved = new Set<number>();
  const activeTurnId = activeRun?.outputSnapshot.window?.turnId;
  for (let i = messages.length - 1; i >= 0; i--) {
    const item = messages[i];
    if (item.role === 'agent' && item.llmRole !== 'user' && item.turnId) {
      outputIndex.set(item.turnId, i);
      continue;
    }
    if (!item.messageId.startsWith('cli-dm-') || !isPeerInput(item)) continue;
    const active = item.turnId ? item.turnId === activeTurnId : item.messageId === activeRun?.commandClientId;
    const target = (item.turnId ? outputIndex.get(item.turnId) : undefined) ?? (active ? messages.length : undefined);
    if (target === undefined || target === i + 1 || before.has(target)) continue;
    moved.add(i);
    before.set(target, item);
  }
  if (!moved.size) return messages;
  const ordered: ConversationMessageView[] = [];
  for (let i = 0; i <= messages.length; i++) {
    const input = before.get(i);
    if (input) ordered.push(input);
    if (i < messages.length && !moved.has(i)) ordered.push(messages[i]);
  }
  return ordered;
}
