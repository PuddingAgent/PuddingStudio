import { createHash } from 'node:crypto';
import { spawnSync } from 'node:child_process';
import { mkdir, readFile } from 'node:fs/promises';
import { join } from 'node:path';
import { setTimeout as delay } from 'node:timers/promises';
import { busClient } from '../CodexPlugins/plugins/chat-http/pudding-bus-client.mjs';
import { providers } from './providers.mjs';
import { runTurn } from './process-turn.mjs';
import { openJournal, serveLease } from './worker.mjs';

const shutdown = new AbortController();
for (const event of ['SIGINT', 'SIGTERM']) process.on(event, () => shutdown.abort());

function decrypt(protectedSk) {
  const command = '$ErrorActionPreference="Stop"; $s=ConvertTo-SecureString ([Console]::In.ReadToEnd()); ' +
    '[Console]::Out.Write([Net.NetworkCredential]::new("",$s).Password)';
  const result = spawnSync('pwsh.exe', ['-NoProfile', '-NonInteractive', '-Command', command],
    { input: protectedSk, encoding: 'utf8', windowsHide: true, timeout: 15000 });
  if (result.status !== 0 || !result.stdout) throw new Error('无法为当前 Windows 用户解密此连接凭据。');
  return result.stdout;
}

async function main(profilePath, signal) {
  if (!profilePath) throw new Error('用法：node run.mjs <连接配置文件>');
  const config = JSON.parse((await readFile(profilePath, 'utf8')).replace(/^\uFEFF/, ''));
  if (!Object.hasOwn(providers, config.provider)) throw new Error('未知 CLI 类型。');
  const driver = providers[config.provider](config.options);
  config.sk = decrypt(config.protectedSk);
  const bus = busClient(config, signal);
  const identity = JSON.stringify([new URL(config.baseUrl).origin, config.workspaceId, config.agentId]);
  const directory = join(process.env.LOCALAPPDATA, 'PuddingStudio', 'cli-agents', 'state');
  await mkdir(directory, { recursive: true });
  const journal = openJournal(join(directory, createHash('sha256').update(identity).digest('hex') + '.sqlite'));
  try {
    while (!signal.aborted) {
      let lease;
      try {
        lease = await bus.register();
        if (lease.workspaceId !== config.workspaceId || lease.agentId !== config.agentId)
          throw new Error('cli.binding_mismatch');
        await serveLease(bus, lease, journal, (text, active) => runTurn(driver, text, active), signal);
      } catch (error) {
        if (signal.aborted) break;
        if ([400, 401, 403, 404].includes(error.status) || error.code === 'agent.adapter_result_conflict' || error.message === 'cli.binding_mismatch' ||
            error.message === 'cli.checkpoint_mismatch' || error.code?.startsWith('ERR_SQLITE')) throw error;
        console.error('连接暂时中断，正在重连。', error.code ?? error.status ?? '');
      } finally {
        if (lease) await busClient(config).disconnect(lease.leaseId).catch(() => {});
      }
      if (!signal.aborted) await delay(3000, null, { signal });
    }
  } finally { journal.close(); }
}

main(process.argv[2], shutdown.signal).catch(error => {
  if (!shutdown.signal.aborted) { console.error(error.message); process.exitCode = 1; }
});
