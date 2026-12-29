import assert from 'node:assert/strict';
import { test } from 'node:test';
import { spawn } from 'node:child_process';
import { fileURLToPath } from 'node:url';
import { codexTurn } from '../../Tools/StudioCliAgents/codex-turn.mjs';
import { acpTurn } from '../../Tools/StudioCliAgents/acp-turn.mjs';
import { dshOutput } from '../../Tools/StudioCliAgents/session-turn.mjs';
import { createProgress } from '../../Tools/StudioCliAgents/cli-progress.mjs';

function capture() {
  const frames = [];
  const progress = createProgress(frame => frames.push(frame));
  return { frames, progress };
}

test('Codex publishes summary, commentary and tool pairs live, never raw reasoning or foreign events', async () => {
  const { frames, progress } = capture();
  const text = [];
  const answer = await codexTurn({ tools: [], cwd: process.cwd(), signal: new AbortController().signal,
    progress, onText: t => text.push(t) }, 'hello', async ({onEvent}) => ({ close(){}, async call(method) {
      if (method === 'thread/start') return {thread:{id:'here'}};
      const emit = (name, data) => onEvent(name,{threadId:'here',turnId:'t',...data});
      emit('turn/started',{turn:{id:'t'}});
      emit('item/reasoning/textDelta',{delta:'private-data'});
      emit('item/reasoning/summaryTextDelta',{delta:'检查项目',itemId:'r'});
      emit('item/started',{item:{type:'agentMessage',phase:'commentary',id:'c'}});
      emit('item/agentMessage/delta',{itemId:'c',delta:'检查文件'});
      emit('item/completed',{item:{type:'agentMessage',phase:'commentary',id:'c',text:'检查文件'}});
      const item={id:'cmd',type:'commandExecution',command:'echo --token=example'};
      emit('item/started',{item,turnId:'previous'});
      emit('item/started',{item,threadId:'other'});
      emit('item/started',{item});
      assert.equal(frames.at(-1).type,'tool_start');
      emit('item/commandExecution/outputDelta',{itemId:item.id,delta:'x'.repeat(2_100_000)+'tail'});
      emit('item/completed',{item:{...item,status:'failed',exitCode:7,durationMs:120}});
      emit('item/completed',{item:{...item,status:'failed',exitCode:7}});
      emit('item/completed',{item:{id:'change',type:'fileChange',status:'completed',changes:[{path:'src/hello.ts',diff:'private-diff'}]}});
      emit('item/started',{item:{id:'m',type:'mcpToolCall',server:'a',tool:'list',arguments:{query:'word'}}});
      emit('item/completed',{item:{id:'m',type:'mcpToolCall',status:'completed',result:{content:[{type:'text',text:'result'}]}}});
      emit('item/started',{item:{id:'last',type:'agentMessage',phase:'final_answer'}});
      emit('item/agentMessage/delta',{itemId:'last',delta:'answer'});
      emit('item/completed',{item:{id:'last',type:'agentMessage',phase:'final_answer',text:'answer'}});
      emit('turn/completed',{turn:{id:'t',status:'completed'}});
  }}));
  progress.finish();
  assert.equal(answer,'answer');
  assert.deepEqual(text,['answer']);
  const starts=frames.filter(x=>x.type==='tool_start'),ends=frames.filter(x=>x.type==='tool_end');
  assert.deepEqual(starts.map(x=>x.category),['shell','write','mcp']);
  assert.deepEqual(starts.map(x=>x.callId),ends.map(x=>x.callId));
  assert.match(starts[0].arguments,/--token=example/);
  assert.match(starts[1].arguments,/hello.ts/);
  assert.equal(ends[0].exitCode,7);
  assert.equal(ends[0].durationMs,120);
  assert.match(ends[0].output,/tail$/);
  assert.match(ends[2].output,/result/);
  assert.ok(JSON.stringify(frames).length<4000);
  assert.doesNotMatch(JSON.stringify(frames),/private-/);
  assert.equal(frames.map(x=>x.delta).join('').split('检查文件').length,2);
});

test('ACP peer shows its own thought summary and a failed command before text', async () => {
  const { frames, progress }=capture();
  const reply=await acpTurn({executable:'agy',timeoutMs:5000,peerReply:true,peerNativeTools:true,progress,
    session:{handle:'bound',stateDirectory:process.cwd()},onText:delta=>frames.push({type:'text',delta})},
    'task',new AbortController().signal,(_,args,opts)=>spawn(process.execPath,
      [fileURLToPath(new URL('./acp-fixture.mjs',import.meta.url)),'peer-stream'],opts));
  progress.finish();
  assert.equal(reply.text,'结束');
  assert.deepEqual(frames.map(x=>x.type),['thinking','tool_start','tool_end','text']);
  assert.equal(frames[0].delta,'检查项目');
  assert.match(frames[1].arguments,/dotnet test/);
  assert.notEqual(frames[2].exitCode,0);
  assert.match(frames[2].output,/test failed/);
});

test('ACP preserves command exits before clipping, across updates and independently of tool completion', async () => {
  const {frames,progress}=capture();
  const header = 'Command exited with code 7.\nCommand output:\n';
  const cases = [
    [{rawOutput:header+'x'.repeat(1200)},7],
    [{content:[{type:'content',content:{type:'text',text:'Duration: 14m36s\r\nCommand exited with code 1.\r\nNo output from the command.'}}]},1],
    [{rawOutput:{exitCode:23,stdout:header}},23],
    [{rawOutput:{exitCode:0,stdout:header}},0],
    [{rawOutput:{exit_code:'-3'}},-3],
    [{partial:{content:[{type:'text',text:header}]}},7],
    [{rawOutput:{output:'Command exited with code 0.\nCommand output:\n'+header}},0],
    [{rawOutput:'ordinary text\n'+header},0],
    [{name:'read_file',rawOutput:header},0],
    [{name:'read_file',durationMs:0},0],
    [{name:'read_file',durationMs:0,status:'failed'},-1],
    [{name:'read_file',durationMs:0,status:'cancelled'},-1],
    [{status:'failed',rawOutput:{exitCode:0}},-1],
    [{status:'cancelled',rawOutput:'Command exited with code 0.'},-1],
    [{status:'failed',rawOutput:{exitCode:5}},5],
    [{rawOutput:'Command exited with code 2147483648.'},-1],
    [{rawOutput:'plain output'},0],
  ];
  await acpTurn({executable:'agy',timeoutMs:5000,userChat:true,progress,
    session:{handle:'bound',stateDirectory:process.cwd()}},'task',new AbortController().signal,
    (_,args,opts)=>spawn(process.execPath,[fileURLToPath(new URL('./acp-fixture.mjs',import.meta.url)),
      'exit-codes',JSON.stringify(cases.map(([result])=>result))],opts));
  progress.finish();
  const ends=frames.filter(f=>f.type==='tool_end');
  assert.deepEqual(ends.map(f=>f.exitCode),cases.map(([,code])=>code));
  assert.equal(ends[0].output,'x'.repeat(512));
});

test('DSH streams installed headless status, tool_call, tool_result and final text in order', () => {
  const {frames, progress}=capture();
  const d=dshOutput(performance,'model',t=>frames.push({type:'text',delta:t}),'a',progress);
  const emit=o=>d.onLine(JSON.stringify(o));
  emit({type:'session',sessionId:'a'});
  emit({type:'status',phase:'step_start',step:2});
  emit({type:'tool_call',sessionId:'wrong',callId:'no',tool:'read'});
  emit({type:'tool_call',callId:'d',tool:'read_file',input:{path:'a.txt'}});
  emit({type:'tool_result',callId:'d',status:'completed',result:'ok'});
  emit({type:'text',text:'done'});
  emit({type:'final',sessionId:'a',reason:{kind:'completed'},text:'done'});
  assert.equal(d.readReply().text,'done');
  progress.finish();
  assert.deepEqual(frames.map(x=>x.type),['progress','tool_start','tool_end','text']);
  assert.match(frames[0].delta,/2/);
  assert.equal(frames[1].category,'read');
  assert.equal(frames[2].exitCode,0);
});

test('DSH keeps structured process codes even when tool_result is completed', () => {
  const {frames,progress}=capture();
  const d=dshOutput(performance,'model',undefined,'a',progress);
  const emit=o=>d.onLine(JSON.stringify(o));
  emit({type:'session',sessionId:'a'});
  for (const [callId, result] of Object.entries({
    a:{exitCode:12}, b:{result:{exit_code:'4'}}, c:{exitCode:0,status:'failed'},
    d:{exitCode:-2147483648}, e:{exitCode:'invalid'}
  })) {
    emit({type:'tool_call',callId,tool:'shell'});
    emit({type:'tool_result',callId,status:'completed',...result});
  }
  assert.deepEqual(frames.filter(f=>f.type==='tool_end').map(f=>f.exitCode),[12,4,-1,-2147483648,-1]);
});

test('progress bounds sustained bursts, closes interrupted calls and never duplicates IDs', () => {
  const {frames,progress}=capture();
  for(let i=0;i<20000;i++)progress.note('thinking','x');
  for(let i=0;i<1000;i++)progress.start(String(i),'read_file','read',{path:'a'.repeat(5000)});
  progress.finish();
  const starts=frames.filter(f=>f.type==='tool_start'), ends=frames.filter(f=>f.type==='tool_end');
  assert.ok(starts.length>0 && starts.length<=256);
  assert.equal(starts.length,ends.length);
  assert.ok(ends.every(f=>f.exitCode!==0));
  assert.ok(frames.length<600 && JSON.stringify(frames).length<500000);
  assert.ok(frames.some(f=>f.delta?.includes('上限')));
});

test('after 256 visible calls only real completions produce bounded, private watchdog checkpoints', () => {
  let now=0;
  const frames=[];
  const progress=createProgress(frame=>frames.push(frame),{now:()=>now});
  const run=(id,output)=>{
    progress.start(id,'shell','shell',{command:'private command'});
    progress.end(id,0,output);
  };
  for(let i=0;i<256;i++) run(String(i),'normal');
  const checkpoints=()=>frames.filter(f=>f.type==='tool_checkpoint');
  progress.start('pending','shell','shell',{});
  assert.equal(checkpoints().length,0);
  run('a','private output');
  for(let i=0;i<1000;i++) run('burst'+i,'private output');
  assert.equal(checkpoints().length,1);
  now+=60000;
  run('b','private output');
  assert.equal(checkpoints().length,1);
  run('c','changed output');
  now+=60000;
  progress.finish();
  const marks=checkpoints();
  assert.equal(marks.length,2);
  assert.match(marks[0].fingerprint,/^[a-f0-9]{64}$/);
  assert.notEqual(marks[0].fingerprint,marks[1].fingerprint);
  assert.doesNotMatch(JSON.stringify(marks),/private/);
  assert.equal(frames.filter(f=>f.type==='tool_end').length,256);
});
