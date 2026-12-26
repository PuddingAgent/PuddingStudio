import { createHash } from 'node:crypto';

// A reporter belongs to one claimed operation. Keep approvals, receipts and answer text separate.
const clip = (v, max) => typeof v === 'string' ? v.slice(0, max) : '';
const tail = v => typeof v === 'string' ? v.slice(-512) : '';
const idOk = v => typeof v === 'string' && v.trim() && v.length <= 160;
const categories = new Set(['read','write','shell','mcp','other']);

function preview(input) {
  if (typeof input === 'string') return JSON.stringify({input:clip(input, 640)});
  const fields = {};
  for (const [k,v] of Object.entries(input ?? {}).slice(0,12)) {
    if (v == null || typeof v === 'object') continue;
    fields[clip(k,64)] = typeof v === 'string' ? clip(v,640) : v;
  }
  const value = JSON.stringify(fields);
  return value.length <= 1024 ? value : JSON.stringify({summary:value.slice(0,448)});
}

export function toolCategory(name) {
  if (/^mcp|__mcp/i.test(name)) return 'mcp';
  if (/bash|shell|command|terminal|exec/i.test(name)) return 'shell';
  if (/edit|write|patch|replace|create|delete/i.test(name)) return 'write';
  if (/read|list|grep|glob|search|view|find/i.test(name)) return 'read';
  return 'other';
}

export function resultText(value) {
  if (typeof value === 'string') return tail(value);
  if (Array.isArray(value)) return value.slice(-3).map(x => tail(x?.text ?? x?.content?.text)).join('\n').slice(-512);
  return tail(value?.stderr || value?.stdout || value?.output || value?.text || value?.message);
}

// A protocol-level completion does not guarantee a successful child process.
export function toolExitCode(value, failed) {
  if (typeof value === 'string' && /^-?\d+$/.test(value)) value = Number(value);
  if (value == null || value === 0) return failed ? -1 : 0;
  return Number.isInteger(value) && value >= -2147483648 && value <= 2147483647 ? value : -1;
}

export function createProgress(send, clock = performance) {
  const calls = new Map(), seen = new Set();
  let nextCheckpoint = 0, lastFingerprint;
  let count = 0, remaining = 16384, pending = '', kind, timer, limited = false;
  let firstActivity;
  function mark() { firstActivity ??= clock.now(); }
  function flush() {
    clearTimeout(timer);
    timer = undefined;
    if (pending && count < 128 && remaining > 0) {
      const delta = pending.slice(0, remaining);
      remaining -= delta.length;
      count++;
      send({type:kind,delta});
    }
    pending = '';
  }
  function note(type, text) {
    if (!text || typeof text !== 'string') return;
    mark();
    if (count >= 128 || remaining <= 0) return;
    if (kind !== type) flush();
    kind = type;
    pending += text.slice(0, 512 - pending.length);
    if (count === 0 || pending.length >= 512) flush();
    else timer ??= setTimeout(flush,150);
  }
  function start(callId, name, category, input) {
    if (!idOk(callId) || seen.has(callId) || calls.has(callId)) return;
    flush();
    mark();
    if (seen.size >= 256) {
      if (!limited) send({type:'progress', delta:'工具明细已达本轮上限。\n'});
      limited = true;
      // Retain only bounded, in-flight previews. Hidden calls never create
      // extra journal rows, even when the driver keeps working for hours.
      if (calls.size < 256)
        calls.set(callId,{hidden:true,name:clip(name,128),args:preview(input),output:''});
      return;
    }
    seen.add(callId);
    calls.set(callId,{at:clock.now(),output:''});
    const args = preview(input);
    send({type:'tool_start',callId,name:clip(name,128).trim() || 'tool',
      category:categories.has(category) ? category : 'other',
      arguments:args.length <= 1024 ? args : '{}'});
  }
  function output(id, delta) {
    const call = calls.get(id);
    if (call && typeof delta === 'string') call.output = tail(call.output + tail(delta));
  }
  function end(callId, exitCode, result, durationMs) {
    const call = calls.get(callId);
    if (!call) return;
    flush();
    calls.delete(callId);
    if (call.hidden) {
      const now = clock.now();
      if (now >= nextCheckpoint) {
        const fingerprint = createHash('sha256').update(JSON.stringify([
          call.name,call.args,exitCode,resultText(result) || call.output
        ])).digest('hex');
        // A repeated poll must not consume the slot for a changed result.
        if (fingerprint === lastFingerprint) return;
        lastFingerprint = fingerprint;
        nextCheckpoint = now + 60000;
        send({type:'tool_checkpoint',fingerprint});
      }
      return;
    }
    const elapsed = Number.isSafeInteger(durationMs) && durationMs >= 0 ? durationMs : Math.round(clock.now()-call.at);
    send({type:'tool_end',callId,exitCode:toolExitCode(exitCode ?? -1,false),
      output:resultText(result) || call.output, durationMs:Math.max(0,Math.min(2147483647,elapsed))});
  }
  function finish() {
    flush();
    for (const [id,call] of calls) if (!call.hidden) end(id,-1,'未收到工具结束状态');
    calls.clear();
  }
  return {note, start, output, end, finish, flush, mark, has:id=>calls.has(id),
    get firstActivity() { return firstActivity; }};
}

// Only public summary deltas, never raw reasoning items, rollout history or file diffs.
export function codexActivity(progress) {
  let commentary, streamedComment, streamedSummary;
  return (method, params) => {
    const item = params.item;
    if (method === 'item/agentMessage/delta' && params.itemId && params.itemId === commentary) {
      streamedComment = true;
      progress.note('progress',params.delta);
    } else if (method === 'item/reasoning/summaryTextDelta') {
      streamedSummary = params.itemId;
      progress.note('thinking',params.delta);
    } else if (method === 'item/commandExecution/outputDelta') {
      progress.output(params.itemId,params.delta);
    } else if (method === 'item/mcpToolCall/progress') {
      progress.output(params.itemId,params.message);
    }
    const done = method === 'item/completed';
    if (!item || (!done && method !== 'item/started')) return;
    const id = item.id;
    if (item.type === 'agentMessage' && item.phase === 'commentary') {
      if (!done) { commentary = id; streamedComment = false; }
      else {
        if (commentary !== id || !streamedComment) progress.note('progress',item.text);
        commentary = undefined;
      }
      return;
    }
    if (item.type === 'reasoning') {
      if (!done) { progress.note('progress','正在思考…\n'); }
      else if (streamedSummary !== id && Array.isArray(item.summary))
        progress.note('thinking',item.summary.filter(s=>typeof s==='string').join('\n'));
      return;
    }
    let category, name, args, output;
    switch(item.type) {
      case 'commandExecution':
        category = 'shell'; name = 'shell'; args = {command:item.command,cwd:item.cwd};
        output = item.aggregatedOutput;
        break;
      case 'fileChange':
      case 'apply_patch': {
        const paths = (item.changes ?? []).slice(0,12).map(c=>c.path).filter(Boolean).join(', ');
        category = 'write'; name = 'apply_patch'; args = {path:paths || item.path};
        output = paths;
        break;
      }
      case 'mcpToolCall':
      case 'dynamicToolCall':
        name = [item.server ?? item.namespace,item.tool].filter(Boolean).join('.');
        category = item.type === 'mcpToolCall' ? 'mcp' : toolCategory(name);
        args = item.arguments;
        output = item.error?.message || item.result?.content || item.contentItems;
        break;
      case 'webSearch':
      case 'imageView':
      case 'collabAgentToolCall':
        name = item.tool || item.type; category = item.type === 'collabAgentToolCall' ? 'other' : 'read';
        args = {query:item.query,path:item.path};
        break;
      default: return;
    }
    progress.start(id,name,category,args);
    if (done) {
      const failed = ['failed','declined','cancelled','canceled','interrupted'].includes(item.status)
        || item.error || item.success === false || item.result?.isError;
      progress.end(id,toolExitCode(item.exitCode,failed),output,item.durationMs);
    }
  };
}
