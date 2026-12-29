import { createInterface } from 'node:readline';
import { execFileSync } from 'node:child_process';
const send = msg => console.log(JSON.stringify({ jsonrpc: '2.0', ...msg }));
const update = (sessionId, text) => send({ method: 'session/update', params: { sessionId, update: {
  sessionUpdate: 'agent_message_chunk', content: { type: 'text', text } } } });
let modelAttempts = 0;
const scenario = process.argv[2];
const commentPermission = scenario === 'comment-allow' || scenario === 'comment-deny';
const managePermission = scenario === 'manage-allow';
const slashPermission = scenario === 'slash-allow';
const hubPermission = scenario === 'permission' || commentPermission || managePermission || slashPermission;
let decisions = 0;
let prompts = 0;
for await (const line of createInterface({ input: process.stdin })) {
  const { id, method, params, result } = JSON.parse(line);
  if (method === 'initialize') send({ id, result: { protocolVersion: 1 } });
  if (method === 'session/load' || method === 'session/new') {
    const [mount] = params.mcpServers;
    if (mount && scenario !== 'lost' && scenario !== 'hub-silent') {
      const args = scenario === 'hub-incomplete' ? mount.args.filter(x => x !== '--manage-tasks') : mount.args;
      if (scenario === 'hub-stale') args[2] = 'pudding-hub-' + 'b'.repeat(40);
      const listed = execFileSync(mount.command, args, {
        windowsHide: true, timeout: 3000, encoding: 'utf8',
        env: { ...process.env, ...Object.fromEntries(mount.env.map(e => [e.name, e.value])) },
        input: JSON.stringify({ jsonrpc: '2.0', method: 'tools/list', id: 1 }) + '\n',
      });
      if (!JSON.parse(listed).result.tools.length) process.exit(19);
    }
    if (scenario?.startsWith('hub-')) {
      send({ id, result: { sessionId: params.sessionId ?? 'fresh' } });
      continue;
    }
  }
  if (scenario?.startsWith('hub-') && method === 'session/prompt') {
    if (scenario === 'hub-prompt-error') {
      send({ id, error: { code: -32603, message: 'cli.hub_unavailable secret' } });
    } else {
      update(params.sessionId, 'ready');
      send({ id, result: { stopReason: 'end_turn' } });
    }
    continue;
  }
  if (scenario?.startsWith('model-')) {
    if (method === 'session/load' || method === 'session/new') {
      if (method === 'session/load' && params.sessionId !== 'bound') process.exit(16);
      const currentModelId = scenario === 'model-current' ? 'chosen' : 'other';
      const models = ['model-current', 'model-removed'].includes(scenario)
        ? { currentModelId, availableModels: [{ modelId: currentModelId, name: 'Current' }] } : undefined;
      send({ id, result: { sessionId: 'bound', models, configOptions: [{ id: 'mode' }] } });
    } else if (method === 'session/set_model') {
      if (params.sessionId !== 'bound' || params.modelId !== 'chosen') process.exit(17);
      modelAttempts++;
      if (scenario === 'model-recover' && modelAttempts === 2) send({ id, result: {} });
      else send({ id, error: { code: -32602, message: scenario === 'model-invalid'
        ? 'Invalid session parameters: secret' : 'Unknown model ID: secret' } });
    } else if (method === 'session/prompt') {
      if (++prompts > 1 || params.sessionId !== 'bound' ||
          !(scenario === 'model-current' && !modelAttempts || scenario === 'model-recover' && modelAttempts === 2))
        process.exit(18);
      update('bound', 'ok');
      send({ id, result: { stopReason: 'end_turn' } });
    }
    continue;
  }
  if (method === 'session/load') {
    if (scenario === 'assignment') {
      const [mount] = params.mcpServers;
      if (mount && (mount.name !== 'puddinghub' || !mount.args.includes('--task-assignment'))) process.exit(20);
    } else if (scenario?.startsWith('peer-') || scenario === 'native' || scenario === 'exit-codes') {
      if (params.mcpServers.length) process.exit(11);
    } else if (scenario) {
      const [mount] = params.mcpServers;
      if ((scenario === 'comment-allow' || scenario === 'slash-allow') && mount.args.pop() !== '--assigned-tasks') process.exit(13);
      if (managePermission && mount.args.pop() !== '--manage-tasks') process.exit(15);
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
    if (scenario === 'exit-codes') {
      const emit = update => send({method:'session/update',params:{sessionId:params.sessionId,update}});
      for (const [i, {name = 'run_command', partial, ...result}] of JSON.parse(process.argv[3]).entries()) {
        const toolCallId = 'exit-' + i;
        emit({sessionUpdate:'tool_call',toolCallId,name,kind:name === 'run_command' ? 'execute' : 'read'});
        if (partial) emit({sessionUpdate:'tool_call_update',toolCallId,status:'in_progress',...partial});
        emit({sessionUpdate:'tool_call_update',toolCallId,status:'completed',...result});
      }
      update(params.sessionId, '结束');
      send({id,result:{stopReason:'end_turn'}});
      continue;
    }
    if (scenario === 'native' || scenario === 'assignment') {
      // Echo the selected option, never execute the supplied operation.
      const toolCall = JSON.parse(process.argv[3]);
      for (const frame of JSON.parse(process.argv[4] ?? '[]'))
        send({ method: 'session/update', params: { sessionId: params.sessionId, update: frame } });
      send({ id: 29, method: 'session/request_permission', params: { sessionId: params.sessionId, toolCall,
        options: [{ kind: 'allow_always', optionId: 'forever' }, { kind: 'allow_once', optionId: 'one' },
          { kind: 'reject_once', optionId: 'no' }] } });
      continue;
    }
    if (scenario === 'peer-stream') {
      const emit = (update, sessionId = params.sessionId) => send({method:'session/update',params:{sessionId,update}});
      emit({sessionUpdate:'agent_thought_chunk',content:{type:'text',text:'wrong-session'}}, 'other');
      emit({sessionUpdate:'agent_thought_chunk',content:{type:'text',text:'检查项目'}});
      const toolCallId='call-1';
      emit({sessionUpdate:'tool_call',toolCallId,kind:'execute',name:'run_command',rawInput:{CommandLine:'dotnet test'}});
      emit({sessionUpdate:'tool_call_update',toolCallId,status:'in_progress'});
      emit({sessionUpdate:'tool_call_update',toolCallId,status:'failed',rawOutput:{stderr:'test failed'}});
      update(params.sessionId, '结束');
      send({id,result:{stopReason:'end_turn'}});
      continue;
    }
    if (++prompts > 1) {
      const content = params.prompt[0].text;
      if (prompts > 2 || params.sessionId !== 'bound' || !content.includes('仅用文字') ||
          content.includes('我们开始') || content.includes('secret')) process.exit(7);
      if (scenario === 'peer-recover') {
        if (!content.includes('同伴来信') || !content.includes('尚未验证')) process.exit(9);
        update('bound', '未读取源码，请提供相关函数片段。');
      }
      if (scenario === 'read-recover') {
        if (!content.includes('未获允许')) process.exit(9);
        update('bound', '已读到项目说明，后续文件暂不可读。');
      }
      if (scenario === 'read-retry' || scenario === 'peer-silent') {
        send({ id:28, method:'session/request_permission', params:{ sessionId:params.sessionId,
          toolCall:{toolCallId:'retry', name:'read_file', kind:'read', rawInput:{Path:'D:\\Project\\again.md'}},
          options:[{kind:'allow_once',optionId:'one'},{kind:'reject_once',optionId:'no'}] } });
        continue;
      }
      send({ id, result:{stopReason:'end_turn', usage:{inputTokens:8, outputTokens:7}} });
      continue;
    }
    if (scenario?.startsWith('read-')) {
      if (!params.prompt[0].text.includes('read_file') && !['我们开始', '看一下，D:\\Project folder'].includes(params.prompt[0].text)) process.exit(8);
      const rawInput = { Path: scenario === 'read-escape' ? 'D:\\Project\\..\\outside.md' : 'D:\\Project\\code_map.md' };
      Object.assign(rawInput, {
        'read-range': { StartLine:1, EndLine:200 }, 'read-strings': { StartLine:'1', EndLine:'200' },
        'read-start': { StartLine:10 }, 'read-end': { EndLine:20 },
        'read-extra': { StartLine:1, CommandLine:'invalid' }, 'read-zero': { StartLine:0 },
        'read-negative': { EndLine:-1 }, 'read-null': { StartLine:null }, 'read-large': { EndLine:2147483648 },
        'read-order': { StartLine:5, EndLine:4 }, 'read-decimal': { StartLine:1.1 },
        'read-malformed': { EndLine:'2; secret' }
      }[scenario]);
      send({ method:'session/update', params:{ sessionId:params.sessionId, update:{
        sessionUpdate:'tool_call', toolCallId:'doc', name:'read_file' } } });
      send({ id:27, method:'session/request_permission', params:{ sessionId:params.sessionId,
        toolCall:{toolCallId:'doc', kind:scenario === 'read-shell' ? 'execute' : 'read', rawInput},
        options:[{kind:'allow_always',optionId:'forever'},{kind:'allow_once',optionId:'one'},{kind:'reject_once',optionId:'no'}] } });
      continue;
    }
    if (scenario === 'empty') { send({ id, result: { stopReason: 'end_turn' } }); continue; }
    if (['directory', 'compound', 'listing', 'recursive', 'peer-recover', 'peer-silent'].includes(scenario)) {
      const input = params.prompt[0].text;
      if (scenario.startsWith('peer-')) {
        if (input !== '我们开始 secret') process.exit(12);
      } else if (input !== '看一下，D:\\Project folder' && (!input.startsWith('看一下，D:\\Project folder\n') || !input.includes('Get-ChildItem -LiteralPath')))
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
    if (hubPermission) {
      const name = managePermission ? process.argv[3]
        : slashPermission ? 'puddinghub/task_comment'
        : commentPermission ? 'mcp__puddinghub__task_comment' : 'mcp__puddinghub__hub_send_message';
      send({ method: 'session/update', params: { sessionId: params.sessionId, update: {
        sessionUpdate: 'tool_call', toolCallId: 'hub', name } } });
      for (const [i, [sessionId, toolCall]] of [
        [params.sessionId, { toolCallId: 'hub' }],
        [params.sessionId, { toolCallId: 'shell', name: 'terminal', title: name }],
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
  if (result && id === 29) {
    update('bound', result.outcome.optionId);
    send({ id: 3, result: { stopReason: 'end_turn' } });
  }
  if (result && id === 27) {
    if (result.outcome?.optionId === 'one') update('bound','项目概览');
    else if (result.outcome?.optionId !== 'no') process.exit(4);
    else if (scenario === 'read-answered') update('bound', '已有答复');
    send({id:3,result:{stopReason:scenario === 'read-cancel' ? 'cancelled' : 'end_turn', usage:{inputTokens:9, outputTokens:2}}});
  }
  if (result && id === 28) {
    if (result.outcome?.optionId !== 'no') process.exit(10);
    send({id:4,result:{stopReason:'end_turn'}});
  }
  if (result && id === 24) {
    if (result.outcome?.optionId === 'one') update('bound', 'example.txt');
    else if (result.outcome?.optionId !== 'no') process.exit(4);
    send({ id: 3, result: { stopReason: 'end_turn' } });
  }
  if (result && hubPermission) {
    if (result.outcome?.optionId !== (id === 21 && scenario !== 'comment-deny' ? 'one' : 'no')) process.exit(3);
    if (++decisions === 3) { update('bound','ok'); send({ id:3,result:{stopReason:'end_turn'} }); }
  }
  if (method === 'session/set_model') {
    if (!scenario && (params.sessionId !== 'bound' || params.modelId !== 'fixture')) process.exit(14);
    if (++modelAttempts === 1) send({ id, error: { code: -32603, message: 'Model catalog unavailable' } });
    else send({ id, result: {} });
  }
}
