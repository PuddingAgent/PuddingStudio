import { createInterface } from 'node:readline';
const send = msg => console.log(JSON.stringify({ jsonrpc: '2.0', ...msg }));
const update = (sessionId, text) => send({ method: 'session/update', params: { sessionId, update: {
  sessionUpdate: 'agent_message_chunk', content: { type: 'text', text } } } });
let modelAttempts = 0;
for await (const line of createInterface({ input: process.stdin })) {
  const { id, method, params } = JSON.parse(line);
  if (method === 'initialize') send({ id, result: { protocolVersion: 1 } });
  if (method === 'session/load') {
    update(params.sessionId, 'old history');
    send({ id, result: {} });
  }
  if (method === 'session/prompt') {
    if (modelAttempts !== 2) throw new Error('Expected model selection to recover before prompting');
    update('other', 'wrong thread');
    update(params.sessionId, 'public answer');
    send({ id, result: { stopReason: 'end_turn', usage: { cachedReadTokens: 0 } } });
  }
  if (method === 'session/set_model') {
    if (++modelAttempts === 1) send({ id, error: { code: -32603, message: 'Model catalog unavailable' } });
    else send({ id, result: {} });
  }
}
