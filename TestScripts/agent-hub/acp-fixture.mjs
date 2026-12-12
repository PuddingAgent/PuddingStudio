import { createInterface } from 'node:readline';
const send = msg => console.log(JSON.stringify({ jsonrpc: '2.0', ...msg }));
const update = (sessionId, text) => send({ method: 'session/update', params: { sessionId, update: {
  sessionUpdate: 'agent_message_chunk', content: { type: 'text', text } } } });
let modelAttempts = 0;
const scenario = process.argv[2];
let decisions = 0;
for await (const line of createInterface({ input: process.stdin })) {
  const { id, method, params, result } = JSON.parse(line);
  if (method === 'initialize') send({ id, result: { protocolVersion: 1 } });
  if (method === 'session/load') {
    if (scenario) {
      const [mount] = params.mcpServers;
      if (mount.name !== 'puddinghub' || mount.command !== process.execPath ||
        mount.args.at(-2) !== 'mcp' || !mount.args.at(-1).startsWith('pudding-hub-')) process.exit(2);
    }
    if (scenario === 'lost') {
      console.error('ECONNRESET secret-stderr-should-not-escape');
      send({ id, error: { code: -32002, message: 'Session not found: secret-handle' } });
      continue;
    }
    update(params.sessionId, 'old history');
    send({ id, result: {} });
  }
  if (method === 'session/prompt') {
    if (scenario === 'empty') { send({ id, result: { stopReason: 'end_turn' } }); continue; }
    if (['directory', 'compound', 'listing', 'recursive'].includes(scenario)) {
      const input = params.prompt[0].text;
      if (!input.startsWith('看一下，D:\\Project folder\n') || !input.includes('Get-ChildItem -LiteralPath'))
        throw new Error('Expected original request and scoped listing instructions');
      const title = 'Get-ChildItem "D:\\Project folder"';
      const toolCall = scenario === 'listing' || scenario === 'recursive'
        ? { toolCallId: 'dir', name: 'list_dir', kind: 'read', title,
          rawInput: { DirectoryPath: 'D:\\Project folder', ...(scenario === 'recursive' && { Recursive: true }) } }
        : { toolCallId: 'dir', name: 'run_command', kind: 'execute', title,
        rawInput: { CommandLine: title + (scenario === 'compound' ? '; Get-Date' : '') } };
      send({ method: 'session/request_permission', id: 24, params: { sessionId: params.sessionId, toolCall,
        options: [{ kind:'allow_always',optionId:'forever' },{ kind:'allow_once',optionId:'one' },{kind:'reject_once',optionId:'no'}] } });
      continue;
    }
    if (scenario === 'region') {
      update(params.sessionId, '⚠');
      update(params.sessionId, ' FAILED_PRECONDITION (code 400): User location is not supported for the API use. secret-provider');
      send({ id, result: { stopReason: 'end_turn' } });
      continue;
    }
    if (scenario === 'stop') { send({ id, result: { stopReason: 'max_tokens' } }); continue; }
    if (scenario === 'permission') {
      send({ method: 'session/update', params: { sessionId: params.sessionId, update: {
        sessionUpdate: 'tool_call', toolCallId: 'hub', name: 'mcp__puddinghub__hub_send_message' } } });
      for (const [i, [sessionId, toolCall]] of [
        [params.sessionId, { toolCallId: 'hub' }],
        [params.sessionId, { toolCallId: 'shell', name: 'terminal', title: 'mcp__puddinghub__hub_send_message' }],
        ['other', { toolCallId: 'hub' }],
      ].entries()) send({ method: 'session/request_permission', id: 21+i, params: { sessionId, toolCall,
        options: [{ kind:'allow_always',optionId:'forever' },{ kind:'allow_once',optionId:'one' },{kind:'reject_once',optionId:'no'}] } });
      continue;
    }
    if (modelAttempts !== 2) throw new Error('Expected model selection to recover before prompting');
    update('other', 'wrong thread');
    for (const [sessionId, used] of [[params.sessionId, 42], ['other', 600], [params.sessionId, -1]])
      send({ method: 'session/update', params: { sessionId, update: { sessionUpdate: 'usage_update', used, size: 8000 } } });
    send({ method: 'session/update', params: { sessionId: params.sessionId, update: {
      sessionUpdate: 'agent_thought_chunk', content: { type: 'text', text: 'private' } } } });
    update(params.sessionId, 'public');
    update(params.sessionId, ' answer');
    send({ id, result: { stopReason: 'end_turn', usage: { cachedReadTokens: 0 } } });
    update(params.sessionId, 'after stop');
  }
  if (result && id === 24) {
    if (result.outcome?.optionId === 'one') update('bound', 'example.txt');
    else if (result.outcome?.optionId !== 'no') process.exit(4);
    send({ id: 3, result: { stopReason: 'end_turn' } });
  }
  if (result && scenario === 'permission') {
    if (result.outcome?.optionId !== (id === 21 ? 'one' : 'no')) process.exit(3);
    if (++decisions === 3) { update('bound','ok'); send({ id:3,result:{stopReason:'end_turn'} }); }
  }
  if (method === 'session/set_model') {
    if (++modelAttempts === 1) send({ id, error: { code: -32603, message: 'Model catalog unavailable' } });
    else send({ id, result: {} });
  }
}
