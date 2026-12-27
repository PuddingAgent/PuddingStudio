import { spawn } from 'node:child_process';
import { createHash } from 'node:crypto';
import { relative } from 'node:path';
import { readFileSync, existsSync, writeFileSync } from 'node:fs';
import { createInterface } from 'node:readline';
import { setTimeout as delay } from 'node:timers/promises';
import { openJournal, recoverReceipt } from '../Tools/StudioCliAgents/worker.mjs';
const lines = createInterface({ input: process.stdin });
const send = data => process.stdout.write(JSON.stringify(data) + '\n');
lines.on('line', async line => {
  const r = JSON.parse(line);
  const journal = openJournal(r.journal);
  const result = await recoverReceipt(r.operation, journal, async text => {
    if (r.operation === 'image-only') {
      const img = r.images?.[0];
      if (!img || Object.keys(img).sort().join() !== 'artifactId,mimeType,path,sha256' ||
          img.mimeType !== 'image/png' || img.artifactId !== 'vision-' + '1'.repeat(32) ||
          !relative(r.session.stateDirectory, img.path).startsWith('.attachments') ||
          createHash('sha256').update(readFileSync(img.path)).digest('hex') !== img.sha256)
        throw new Error('cli.images_invalid');
    }
    if (r.progress && r.operation === 'checkpoints') {
      const { createProgress } = await import('../Tools/StudioCliAgents/cli-progress.mjs');
      const progress = createProgress(frame => send({...frame,turnId:r.operation}));
      for (let i=0;i<257;i++) {
        progress.start(String(i),'shell','shell',{command:'build'});
        progress.end(String(i),0,'ok');
      }
      progress.finish();
      return 'done';
    }
    if (r.progress && r.operation === 'activity') {
      const emit = data => send({turnId:r.operation,...data});
      emit({type:'progress',delta:'正在连接'});
      emit({type:'thinking',delta:'开始检查'});
      emit({type:'tool_start',callId:'call',name:'shell',category:'shell',arguments:'{"command":"dotnet test"}'});
      while (!existsSync('continue')) await delay(15);
      emit({type:'tool_end',callId:'call',exitCode:5,output:'failed',durationMs:170});
      emit({type:'delta',delta:'公开答复'});
    }
    if (r.stream && r.operation === 'live') {
      send({ type: 'delta', turnId: r.operation, delta: '公开' });
      while (!existsSync('continue')) await delay(15);
      send({ type: 'delta', turnId: r.operation, delta: '答复' });
    }
    if (r.session && r.operation === 'hub-offline') {
      const error = new Error('cli.hub_unavailable');
      error.diagnostic = { phase: 'session/load', cause: 'hub_list_missing', stderr: 'raw stderr must stay private' };
      throw error;
    }
    if (r.session && r.operation === 'catalog-offline') {
      const error = new Error('cli.model_catalog_unavailable');
      error.diagnostic = { phase: 'session/set_model', rpcCode: -32602, stderr: 'raw stderr must stay private' };
      throw error;
    }
    if (r.session && r.operation === 'unavailable-model') {
      const error = new Error('cli.acp_provider_failed');
      error.diagnostic = { phase: 'session/prompt', cause: 'region_unsupported', providerStatus: 'FAILED_PRECONDITION',
        providerCode: 400, stopReason: 'end_turn', stderr: 'raw stderr must stay private' };
      throw error;
    }
    if (r.session) return JSON.stringify({ handle: r.session.handle ?? 'fixture-thread', text: '公开答复',
      modelId: r.session.model ?? 'fixture-default',
      usage: { inputTokens: 10, outputTokens: 2, cacheReadTokens: 4, cacheCreationTokens: null,
        firstTextMs: 20, elapsedMs: 30, inputIncludesCache: true } });
    const file = 'executions';
    writeFileSync(file, String(existsSync(file) ? Number(readFileSync(file)) + 1 : 1));
    if (text === 'hang') {
      const grandchild = spawn(process.execPath, ['-e', 'setInterval(()=>{},1000)'], { stdio: 'ignore' });
      writeFileSync('child', String(grandchild.pid));
      await new Promise(() => {});
    }
    if (text === 'crash') process.exit(20);
    if (text === 'echo_permission_mode') return String(r.permissionMode ?? '');
    return text;
  }, r.text, new AbortController().signal);
  journal.close();
  if (r.text === 'lost_ack' && !existsSync('lost')) { writeFileSync('lost','1'); process.exit(21); }
  send({ type: 'receipt', ...result });
  lines.close(); process.stdin.destroy();
});
send({ type: 'ready' });
