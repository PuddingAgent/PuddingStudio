// Runs as "node app-server" inside an isolated, temporary Git worktree during integration tests.
const { createInterface } = require('node:readline');
const send = obj => process.stdout.write(JSON.stringify(obj) + '\n');
const answer = (id, result) => send({ id, result });
createInterface({ input: process.stdin }).on('line', line => {
  const req = JSON.parse(line);
  if (req.method === 'initialize') answer(req.id, {});
  if (req.method === 'thread/start') answer(req.id, {thread: {id: 'thread'}});
  if (req.method === 'turn/start') {
    answer(req.id, {turn: {id: 'turn'}});
    const marker = req.params.input[0].text;
    if (marker === 'hold-for-shutdown') {
      require('node:fs').writeFileSync('active-cli.pid', String(process.pid));
      return;
    }
    send({id: 'call', method: 'item/tool/call', params: {threadId: 'thread', turnId: 'turn', callId: 'same-provider-call',
      tool: 'studio_save_note', arguments: marker === 'escape' ? {text: marker, path: '../outside'} : {text: marker}}});
  }
  if (req.id === 'call') {
    const text = req.result?.contentItems?.[0]?.text ?? 'cli.tool_denied';
    send({method: 'item/completed', params: {threadId: 'thread', item: {type: 'agentMessage', phase: 'final_answer', text}}});
    send({method: 'turn/completed', params: {threadId: 'thread', turn: {status: 'completed'}}});
  }
});
