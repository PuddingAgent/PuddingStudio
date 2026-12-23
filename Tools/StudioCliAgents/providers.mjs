import { existsSync } from 'node:fs';
import { basename, dirname, join } from 'node:path';
import { fileURLToPath } from 'node:url';

// Drivers describe one noninteractive turn. Only stdin carries Studio message text.
// Each driver must expose only the public final answer through readReply.
export function dshPermissionArgs(options = {}) {
  // DSH has no per-operation Core callback. Only the host's verified, unscoped
  // worktree can opt in to writes. Never fall through to the main-chat policy.
  if (options.taskAssignment === true || options.permissionMode?.startsWith('task-')) {
    const write = options.permissionMode === 'task-worktree' && options.peerReply === true &&
      options.peerNativeTools === true;
    return ['--permission-mode', write ? 'workspace-write' : 'read-only', '--approval-policy', 'never'];
  }
  const limited = Boolean(options.peerReply && !options.peerNativeTools);
  if (limited) return ['--permission-mode', 'read-only', '--approval-policy', 'never'];
  const isFull = options.permissionMode === 'full' || options.permissionMode === 'fullTemporary';
  if (isFull) return ['--permission-mode', 'danger-full-access', '--approval-policy', 'never'];
  return ['--permission-mode', 'workspace-write', '--approval-policy', 'ask'];
}

export const providers = {
  dsh(options = {}) {
    const args = ['--profile', 'headless'];
    if (options.useDesktopAccount === true)
      args.push('--patch', fileURLToPath(new URL('./dsh-account.yml', import.meta.url)));
    args.push(...dshPermissionArgs(options), '-');
    if (process.platform !== 'win32' || (options.executable && basename(options.executable).toLowerCase() === 'dsh.exe'))
      return { file: options.executable ?? 'dsh', args, readReply: finalText };
    const root = options.executable ? dirname(options.executable) : join(process.env.LOCALAPPDATA, 'Programs', 'DeepSeek Harness');
    // Use the installed dsh.cmd entry point's Electron runtime directly, without cmd.exe.
    return { file: join(root, 'DeepSeek Harness.exe'), env: { ELECTRON_RUN_AS_NODE: '1' },
      args: ['--expose-internals', join(root, 'resources', 'app.asar', 'dsh', 'node_modules',
        '@deepseek-ai', 'dsh-desktop-host', 'lib', 'cli.js'), ...args], readReply: finalText };
  },
  antigravity(options = {}) {
    const installed = process.platform === 'win32' && join(process.env.LOCALAPPDATA, 'agy', 'bin', 'agy.exe');
    return { file: installed && existsSync(installed) ? installed : 'agy',
      args: [...(options.peerReply && !options.peerNativeTools ? ['--sandbox'] : []), '--disable-slash-commands', '--input-format', 'stream-json', '--output-format', 'stream-json'],
      encode: text => JSON.stringify({ event: 'user', message: { content: text } }) + '\n',
      readReply: stdout => {
        const results = stdout.trim().split(/\r?\n/).filter(Boolean).map(line => JSON.parse(line))
          .filter(frame => frame.event === 'result');
        if (results.length !== 1 || results[0].result?.status !== 'SUCCESS')
          throw new Error('cli.no_successful_result');
        return finalText(results[0].result.response ?? '');
      } };
  },
};

function finalText(stdout) {
  const text = stdout.trim();
  if (!text) throw new Error('cli.empty_reply');
  if (text.length > 16000) throw new Error('cli.reply_too_long');
  return text;
}
