import { spawn, spawnSync } from 'node:child_process';
import { mkdtemp, realpath, rm } from 'node:fs/promises';
import { tmpdir } from 'node:os';
import { dirname, join } from 'node:path';
import { createInterface } from 'node:readline';

function stopChild(child) {
  if (!child.pid || child.exitCode !== null || child.signalCode !== null) return;
  if (process.platform === 'win32') {
    spawnSync('taskkill.exe', ['/PID', String(child.pid), '/T', '/F'], { windowsHide: true, stdio: 'ignore', timeout: 5000 });
  }
  child.kill();
}

export async function runTurn(driver, text, signal, timeoutMs = 180000, workingDirectory) {
  signal.throwIfAborted();
  const temporaryRoot = workingDirectory ? null : await realpath(tmpdir());
  const cwd = workingDirectory ?? await mkdtemp(join(temporaryRoot, 'pudding-cli-turn-'));
  try {
    const stop = AbortSignal.any([signal, AbortSignal.timeout(timeoutMs)]);
    stop.throwIfAborted();
    return await new Promise((resolve, reject) => {
      const child = spawn(driver.file, driver.args, {
        cwd, env: { ...process.env, ...driver.env }, windowsHide: true, shell: false, stdio: ['pipe', 'pipe', 'pipe'],
      });
      let stdout = '', stderr = '', bytes = 0;
      let failure;
      function cancel(reason) {
        if (!failure) failure = reason;
        stopChild(child);
      }
      const abort = () => cancel(signal.aborted ? 'cli.interrupted' : 'cli.timeout');
      stop.addEventListener('abort', abort, { once: true });
      child.stdout.setEncoding('utf8').on('data', chunk => {
        if (driver.onLine) return; // Streaming drivers bound each frame, not cumulative tool output.
        bytes += Buffer.byteLength(chunk);
        if (bytes > 1024 * 1024) cancel('cli.output_limit');
        else stdout += chunk;
      });
      if (driver.onLine) createInterface({ input: child.stdout }).on('line', line => {
        if (line.length > 4_000_000) return cancel('cli.output_limit');
        if (!failure) try { driver.onLine(line); } catch { cancel('cli.invalid_reply'); }
      });
      child.stderr.setEncoding('utf8').on('data', chunk => { stderr = (stderr + chunk).slice(-4096); });
      child.on('error', () => { failure = 'cli.launch_failed'; });
      child.stdin.on('error', error => { if (error.code !== 'EPIPE') cancel('cli.input_failed'); });
      child.once('close', code => {
        stop.removeEventListener('abort', abort);
        if (failure) return reject(new Error(failure));
        if (code !== 0) {
          const reason = /ACCOUNT_SIGN_IN_REQUIRED|MISSING_CREDENTIAL|not (?:logged|signed) in|authentication required|api key.*(?:missing|not set)/i.test(stderr)
            ? 'cli.auth_required' : /EPERM|EACCES|access (?:is )?denied/i.test(stderr)
              ? 'cli.access_denied' : 'cli.exit_' + (code ?? 'unknown');
          return reject(new Error(reason));
        }
        try { resolve(driver.readReply(stdout)); } catch { reject(new Error('cli.invalid_reply')); }
      });
      child.stdin.end(driver.encode ? driver.encode(text) : text, 'utf8');
    });
  } finally {
    if (dirname(cwd) === temporaryRoot)
      await rm(cwd, { recursive: true, force: true, maxRetries: 3, retryDelay: 100 });
  }
}
