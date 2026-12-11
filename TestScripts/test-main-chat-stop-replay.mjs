import assert from 'node:assert/strict';
import { randomUUID } from 'node:crypto';
import { createServer } from 'node:http';
import { createRequire } from 'node:module';

const { chromium } = createRequire(
  new URL('../Source/PuddingPlatformAdmin/package.json', import.meta.url)
)('@playwright/test');
const address = new URL(process.argv[2]);
assert.equal(address.hostname, '127.0.0.1');
const mark = 'stop-' + randomUUID();
const reply = 'visible-' + randomUUID();
const workflowMark = 'workflow-' + randomUUID();
const report =
  'SUMMARY: The deterministic Workflow fixture successfully processed this isolated request.\nCHANGES: No files changed.\nEVIDENCE: The fixture received the authorized node prompt and returned this receipt.\nRISKS: None.\nBLOCKERS: None.';
const provider = createServer((req, res) => {
  let body = '';
  req.on('data', (chunk) => {
    body += chunk;
  });
  req.on('end', () => {
    if (!body.includes(mark) && body.includes(workflowMark)) {
      const request = JSON.parse(body);
      if (request.stream) {
        res.writeHead(200, { 'Content-Type': 'text/event-stream' });
        for (const choice of [
          { index: 0, delta: { role: 'assistant', content: report }, finish_reason: null },
          { index: 0, delta: {}, finish_reason: 'stop' },
        ])
          res.write(
            'data: ' +
              JSON.stringify({
                id: 'node-fixture',
                model: 'fixture',
                choices: [choice],
                usage: { prompt_tokens: 5, completion_tokens: 2, total_tokens: 7 },
              }) +
              '\n\n'
          );
        res.end('data: [DONE]\n\n');
      } else {
        res
          .writeHead(200, { 'Content-Type': 'application/json' })
          .end(
            JSON.stringify({
              id: 'node-fixture',
              model: 'fixture',
              choices: [
                { index: 0, message: { role: 'assistant', content: report }, finish_reason: 'stop' },
              ],
              usage: { prompt_tokens: 5, completion_tokens: 2, total_tokens: 7 },
            })
          );
      }
      return;
    }
    if (!body.includes(mark)) {
      res.writeHead(404).end();
      return;
    }
    res.writeHead(200, { 'Content-Type': 'text/event-stream' });
    const chunk = {
      id: 'local',
      object: 'chat.completion.chunk',
      model: 'fixture',
      choices: [{ index: 0, delta: { role: 'assistant', content: reply }, finish_reason: null }],
    };
    res.write('data: ' + JSON.stringify(chunk) + '\n\n');
    const next = setTimeout(() => {
      chunk.choices[0].delta = { content: '.' };
      res.write('data: ' + JSON.stringify(chunk) + '\n\n');
    }, 300);
    const timer = setInterval(() => res.write(': waiting\n\n'), 1000);
    res.on('close', () => {
      clearTimeout(next);
      clearInterval(timer);
    });
  });
});
await new Promise((resolve) => provider.listen(0, '127.0.0.1', resolve));
const browser = await chromium.launch({ channel: 'msedge', headless: true });
try {
  const page = await browser.newPage();
  page.setDefaultTimeout(30000);
  let headers = {};
  async function post(route, data) {
    const response = await page.request.post(new URL(route, address).href, { headers, data });
    assert(response.ok(), route + ' HTTP ' + response.status());
    return response.json();
  }
  const { token } = await post('/api/bootstrap/complete', {
    admin: {
      userId: 'fixture-admin',
      displayName: 'Replay operator',
      email: 'fixture@example.test',
      password: randomUUID() + 'Az9',
    },
  });
  assert(token);
  headers = { Authorization: 'Bearer ' + token };
  await post('/api/llm/providers', {
    providerId: 'test-local',
    name: 'local',
    baseUrl: 'http://127.0.0.1:' + provider.address().port + '/v1',
    apiKey: 'fixture',
    isEnabled: true,
  });
  await post('/api/llm/providers/test-local/models', {
    modelId: 'fixture',
    name: 'fixture',
    protocol: 'openai',
    maxContextTokens: 32768,
    maxOutputTokens: 2048,
    isEnabled: true,
  });
  const pipeline = '/api/workspaces/default/pipelines';
  await post(pipeline + '/definitions', {
    language: 'yaml',
    source:
      'graphId: smoke-node\ntitle: fixture\ndefaultIsolation:\n  mode: directoryWeakIsolation\nnodes:\n  - nodeId: worker\n    title: ' +
      workflowMark +
      '\n    kind: subAgent\n    completionGate:\n      requireL1Pass: false\n      l2Checker:\n        enabled: false\nedges: []',
  });
  const { runId } = await post(pipeline + '/runs', {
    graphId: 'smoke-node',
    initialPrompt: workflowMark,
    defaultNodeRouteKey: 'test-local/fixture',
  });
  assert(runId);
  let node;
  for (let attempt = 0; attempt < 120; attempt++) {
    const response = await page.request.get(new URL(pipeline + '/runs/' + runId, address).href, {
      headers,
    });
    assert(response.ok(), 'read Workflow ' + response.status());
    node = (await response.json()).nodes[0];
    if (node.actualSubSessionId || node.lastQuestionForHuman) break;
    await new Promise((resolve) => setTimeout(resolve, 500));
  }
  assert(
    node.actualSubSessionId &&
      node.messages.some((m) => m.content.includes('deterministic Workflow fixture')),
    'Workflow node result ' + node.status + ' ' + (node.lastVerificationSummary || '')
  );
  // Keep this fixture private, then exercise the same authenticated reader before and after a read-only grant.
  const restricted = await page.request.put(new URL('/api/workspaces/default', address).href, {
    headers,
    data: {
      name: 'Isolated workspace',
      isEnabled: true,
      companyAccessPolicy: 'None',
      teamAccessPolicy: 'None',
    },
  });
  assert(restricted.ok());
  const password = randomUUID() + 'Az9';
  await post('/api/users', {
    userId: 'evidence-reader',
    username: 'evidence-reader',
    email: 'reader@example.test',
    password,
    userType: 'SimpleUser',
  });
  const login = await post('/api/login/account', {
    username: 'evidence-reader',
    password,
    type: 'account',
  });
  assert(login.token);
  const readerHeaders = { Authorization: 'Bearer ' + login.token };
  async function readEvidence(expected) {
    const get = (route) => page.request.get(new URL(route, address).href, { headers: readerHeaders });
    const search = await page.request.post(new URL('/api/messages/search', address).href, {
      headers: readerHeaders,
      data: { workspaceId: 'default', query: workflowMark, searchTopics: false },
    });
    const detail = await get(pipeline + '/runs/' + runId);
    const events = await get(
      '/api/sessions/' + encodeURIComponent(node.subSessionId) + '/events?limit=100'
    );
    const tasks = await get('/api/workspaces/default/tasks');
    for (const response of [search, detail, events, tasks])
      assert.equal(response.status(), expected, new URL(response.url()).pathname);
    if (expected === 200) {
      assert((await detail.json()).nodes[0].actualSubSessionId);
      assert((await events.json()).events.some((e) => e.type === 'turn.completed'));
      assert((await search.json()).matches.some((m) => m.sessionId === node.subSessionId));
    }
  }
  await readEvidence(404);
  await post('/api/workspaces/default/members', { userId: 'evidence-reader', accessLevel: 'ReadOnly' });
  await readEvidence(200);
  const denied = await page.request.post(new URL(pipeline + '/runs/' + runId + '/step', address).href, {
    headers: readerHeaders,
  });
  assert.equal(denied.status(), 404);
  console.log('Workflow returned durable native child evidence.');
  const { agentId } = await post('/api/workspaces/default/agents', {
    name: 'Replay fixture',
    preferredProviderId: 'test-local',
    preferredModelId: 'fixture',
    isEnabled: true,
  });
  assert(agentId);
  await page.addInitScript((value) => localStorage.setItem('pudding_token', value), token);
  await page.goto(
    new URL('/admin/chat?workspaceId=default&agentId=' + encodeURIComponent(agentId), address).href
  );
  const input = page.getByTestId('chat-input');
  await input.fill(mark);
  const accepted = page.waitForResponse(
    (r) => r.request().method() === 'POST' && new URL(r.url()).pathname.endsWith('/turns')
  );
  await page.getByTestId('chat-send').click();
  const submitted = await accepted;
  assert(submitted.ok());
  const eventsUrl = new URL(
    '/api/sessions/' + new URL(submitted.url()).pathname.split('/').at(-2) + '/events?limit=200',
    address
  );
  let streamed = false;
  for (let i = 0; i < 100 && !streamed; i++) {
    const response = await page.request.get(eventsUrl.href, { headers });
    assert(response.ok());
    streamed = (await response.json()).events.some((e) => e.payload?.delta?.includes(reply));
    if (!streamed) await new Promise((resolve) => setTimeout(resolve, 200));
  }
  assert(streamed, 'partial answer committed before stop');
  const control = page.waitForResponse(
    (r) => r.request().method() === 'POST' && new URL(r.url()).pathname.endsWith('/cancel')
  );
  await page.getByTestId('chat-stop').click();
  const receipt = await control;
  assert(receipt.ok(), 'stop HTTP ' + receipt.status());
  const [, session, turn] = new URL(receipt.url()).pathname.match(
    /conversations\/([^/]+)\/turns\/([^/]+)\/cancel$/
  );
  const replay = new URL('/api/sessions/' + session + '/events?limit=200', address);
  let events;
  for (let i = 0; i < 60; i++) {
    const response = await page.request.get(replay.href, { headers });
    assert(response.ok());
    events = (await response.json()).events.filter((e) => e.turnId === turn);
    if (events.some((e) => e.type === 'turn.cancelled')) break;
    await new Promise((resolve) => setTimeout(resolve, 500));
  }
  assert.deepEqual(
    events
      .filter((e) => ['turn.cancelled', 'turn.completed', 'turn.failed'].includes(e.type))
      .map((e) => e.type),
    ['turn.cancelled']
  );
  assert(events.some((e) => JSON.stringify(e.payload).includes(reply)));
  await page.reload();
  await page.waitForFunction((text) => document.body.innerText.includes(text), mark);
  await page.waitForFunction((text) => document.body.innerText.includes(text), reply);
  await page.getByTestId('chat-stop').waitFor({ state: 'hidden' });
  console.log('Main Chat stop acknowledged, one cancelled terminal, input and partial reply replayed.');
  const successor = await post('/api/session', {
    workspaceId: 'default',
    agentTemplateId: 'global:general-assistant',
    title: 'successor',
  });
  const binding = {
    workspaceId: 'default',
    principalKind: 'agent',
    principalId: agentId,
    successorSessionId: successor.sessionId,
  };
  await post('/api/session/main/rebind', binding);
  await post('/api/session/main/rebind', binding);
  const switches = await page.request.get(
    new URL('/api/sessions/' + successor.sessionId + '/events?limit=100', address).href,
    { headers }
  );
  const receipts = (await switches.json()).events.filter((e) => e.type === 'SessionSwitched');
  assert.equal(receipts.length, 1);
  assert.equal(receipts[0].payload.sourceSessionId, session);
  assert.equal(receipts[0].payload.newSessionId, successor.sessionId);
} finally {
  await browser.close();
  provider.closeAllConnections();
  await new Promise((resolve) => provider.close(resolve));
}
