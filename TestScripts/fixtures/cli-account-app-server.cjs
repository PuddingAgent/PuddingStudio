// Codex protocol peer for the isolated creation test. The account store belongs to this fixture.
const { readFileSync } = require('node:fs');
const { createInterface } = require('node:readline');
const send = frame => process.stdout.write(JSON.stringify(frame) + '\n');
createInterface({ input: process.stdin }).on('line', async line => {
  const req = JSON.parse(line);
  if (req.method === 'initialize') send({ id: req.id, result: {} });
  if (req.method === 'thread/start') send({ id: req.id, result: { thread: { id: 'thread' } } });
  if (req.method !== 'turn/start') return;
  send({ id: req.id, result: { turn: { id: 'turn' } } });
  const profile = JSON.parse(readFileSync(readFileSync('fixture-profile-path', 'utf8'), 'utf8'));
  const res = await fetch(profile.endpoint, { headers: { Authorization: 'Bearer ' + profile.key } });
  const text = req.params.input[0].text;
  let answer = text.includes('role-marker') ? 'role-ok' : 'missing-role';
  const peer = /fixture-(send|fail):([\w.-]+)$/.exec(text);
  if (peer) {
    const ticket = /studioDm 必须为 ([a-f0-9]+)/.exec(text)?.[1];
    answer = JSON.stringify({ studioDm: ticket, to: peer[2],
      text: peer[1] === 'fail' ? 'fixture-fail-recipient' : 'fixture-private-message' });
  }
  if (text.endsWith('fixture-directory')) {
    const data = JSON.parse(text.split('\n').find(line => line.startsWith('{"contacts":')));
    answer = data.contacts.map(p => p.id).sort().join(',');
  }
  if (text.includes('fixture-private-message') && !peer) answer = 'fixture-reply';
  const ok = res.ok && !text.includes('fixture-fail-recipient');
  if (ok) send({ method: 'item/completed', params: { threadId: 'thread', item: {
    type: 'agentMessage', phase: 'final_answer', text: answer,
  } } });
  send({ method: 'turn/completed', params: { threadId: 'thread', turn: ok
    ? { status: 'completed' } : { status: 'failed', error: { message: '401 unauthorized' } } } });
});
