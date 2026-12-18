import { execFile } from 'node:child_process';
import { isAbsolute } from 'node:path';
import { promisify } from 'node:util';
import { connect } from '../CodexPlugins/plugins/chat-http/app-server.mjs';
import { providers } from './providers.mjs';

// Built-in DSH aliases. A custom headless profile may also accept other identifiers.
export const dshModels = { 'deepseek-flash': 'DeepSeek V4.1 Flash', 'deepseek-v4-pro': 'DeepSeek V4 Pro' };

const sonnetOrder = ['claude-sonnet-5-5-high', 'claude-sonnet-5-5-medium', 'claude-sonnet-5-5-low'];

function modelSortRank(id) {
  const lower = id.toLowerCase();
  const preferredIndex = sonnetOrder.indexOf(lower);
  if (preferredIndex !== -1) return [0, preferredIndex];
  if (lower.startsWith('claude-sonnet-5-5')) return [0, sonnetOrder.length];
  if (lower.startsWith('claude-opus-5-5')) return [2, 0];
  return [1, 0];
}

export function sortModelEntries(entries) {
  return entries
    .map((entry, index) => ({ entry, index, rank: modelSortRank(entry[0]) }))
    .sort((a, b) => a.rank[0] - b.rank[0] || a.rank[1] - b.rank[1] || a.index - b.index)
    .map(item => item.entry);
}

// Only operator-selected binaries and fixed read-only commands. No prompt or thread is created.
export async function listModels({ driver, executable }, open = connect, run = promisify(execFile)) {
  if (driver === 'dsh') return dshModels;
  if (driver === 'antigravity') executable ??= providers.antigravity().file;
  if (!executable || !isAbsolute(executable)) return {};
  let models;
  if (driver === 'antigravity') {
    const { stdout } = await run(executable, ['models'], { windowsHide: true, maxBuffer: 256 * 1024, timeout: 25000 });
    models = stdout.trim().split(/\r?\n/)
      .map(line => line.split('\t', 2))
      .filter(pair => pair.length === 2)
      .map(([id, name]) => [id.trim(), name]);
  } else if (driver === 'codex') {
    const rpc = await open({ executable, cwd: process.cwd() });
    try {
      const { data } = await rpc.call('model/list', { limit: 100, includeHidden: false });
      models = data.filter(m => !m.hidden).map(m => [m.model ?? m.id, m.displayName]);
    } finally { rpc.close(); }
  } else return {};
  const valid = models
    .filter(([id]) => typeof id === 'string' && /^[\w][\w./:+-]{0,127}$/.test(id))
    .slice(0, 100)
    .map(([id, name]) => [id, typeof name === 'string' && name.trim() ? name.trim().slice(0, 128) : id]);
  return Object.fromEntries(sortModelEntries(valid));
}
