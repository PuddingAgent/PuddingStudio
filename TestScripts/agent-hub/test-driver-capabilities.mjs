// Run on the signed-in Windows machine with Node 22+. Uses only disposable test conversations.
import { execFileSync, spawn } from 'node:child_process';
import { randomUUID } from 'node:crypto';
import { existsSync, mkdirSync, mkdtempSync, readFileSync, writeFileSync } from 'node:fs';
import { dirname, join, resolve } from 'node:path';
import { createInterface } from 'node:readline';
import { fileURLToPath } from 'node:url';
import { providers } from '../../Tools/StudioCliAgents/providers.mjs';
import { connect } from '../../Tools/CodexPlugins/plugins/chat-http/app-server.mjs';

const here = dirname(fileURLToPath(import.meta.url));
const scratch = resolve(here, '../../.work/hub-s0');
mkdirSync(scratch, { recursive: true });
const run = mkdtempSync(join(scratch, 'run-'));
const requested = process.argv.slice(2);
const ids = requested.length ? requested : ['dsh', 'codex', 'antigravity'];
const nonce = () => randomUUID().slice(0, 12);
const mkdir = path => { mkdirSync(path, { recursive: true }); return path; };
const quote = JSON.stringify;
const recall = 'Reply with just the test word given in the previous message. If no word was given reply NONE. Do not use tools.';

function numericUsage(value) {
  return Object.fromEntries(Object.entries(value ?? {}).filter(([k, v]) =>
    /token|cache|input|output/i.test(k) && typeof v === 'number'));
}

function streamTurn(driver, args, cwd, text, env) {
  const start = Date.now();
  return new Promise((resolveTurn, reject) => {
    const child = spawn(driver.file, args, { cwd, windowsHide: true, stdio: ['pipe', 'pipe', 'ignore'],
      env: { ...process.env, ...driver.env, ...env } });
    const result = { text: '', usage: {}, firstTextMs: null };
    const timer = setTimeout(() => {
      if (child.pid) spawn('taskkill', ['/pid', String(child.pid), '/t', '/f'], { windowsHide: true, stdio: 'ignore' });
    }, 90000);
    child.once('error', () => { clearTimeout(timer); reject(new Error('launch_failed')); });
    child.once('close', code => { clearTimeout(timer); resolveTurn({ ...result, exit: code }); });
    child.stdin.on('error', () => {});
    child.stdin.end(driver.encode ? driver.encode(text) : text);
    createInterface({ input: child.stdout }).on('line', line => {
      let o;
      try { o = JSON.parse(line); } catch { return; }
      result.id ??= o.sessionId ?? o.conversation_id;
      if (o.type === 'final') result.text = o.text;
      if (o.event === 'result') {
        result.id ??= o.result.conversation_id;
        result.text = o.result.response ?? '';
        result.usage = numericUsage(o.result.usage);
      }
      if (o.type === 'status' && o.usage) result.usage = numericUsage(o.usage);
      if (o.type === 'text' && o.text && result.firstTextMs === null) result.firstTextMs = Date.now() - start;
    });
  });
}

function installedCodex() {
  if (process.env.STUDIO_TEST_CODEX) return process.env.STUDIO_TEST_CODEX;
  const script = "(Get-AppxPackage OpenAI.Codex | Sort-Object Version -Descending | Select-Object -First 1).InstallLocation";
  const location = execFileSync('powershell.exe', ['-NoProfile', '-Command', script], { encoding: 'utf8', windowsHide: true }).trim();
  return location ? join(location, 'app/resources/codex.exe') : 'codex';
}

async function codexTurn(fixture, cwd, previous, prompt, steer) {
  const { stampArgs, config } = fixture;
  const done = Promise.withResolvers();
  done.promise.catch(() => {});
  let threadId, text = '', usage = {}, firstTextMs = null;
  const start = Date.now();
  const rpc = await connect({ executable: installedCodex(), cwd, onClose: () => done.reject(new Error('closed')),
    onEvent(method, p) {
      if (!threadId || p.threadId !== threadId) return;
      if (method === 'thread/tokenUsage/updated') usage = numericUsage(p.tokenUsage?.last);
      if (method === 'item/agentMessage/delta' && firstTextMs === null) firstTextMs = Date.now() - start;
      if (method === 'item/completed' && p.item?.type === 'agentMessage' && p.item.phase !== 'commentary') text = p.item.text;
      if (method === 'turn/completed') done.resolve(p.turn.status);
    } });
  const timeout = setTimeout(() => done.reject(new Error('timeout')), 90000);
  try {
    const params = { cwd, sandbox: 'read-only', approvalPolicy: 'never', config: { ...config,
      mcp_servers: { studios0: { command: process.execPath, args: stampArgs } } } };
    const { thread } = previous ? await rpc.call('thread/resume', { ...params, threadId: previous }) :
      await rpc.call('thread/start', { ...params, ephemeral: false });
    threadId = thread.id;
    const listing = await rpc.call('skills/list', { cwds: [cwd], forceReload: true }).catch(() => null);
    const skillListed = listing?.data?.some(d => d.skills?.some(s => s.name === 'studio-s0-probe' && resolve(s.path) === fixture.skillPath));
    const { turn } = await rpc.call('turn/start', { threadId, input: [{ type: 'text', text: prompt }] });
    let steerAccepted;
    if (steer) {
      steerAccepted = await rpc.call('turn/steer', { threadId, expectedTurnId: turn.id,
        input: [{ type: 'text', text: 'Continue following the test instructions.' }] }).then(() => true, () => false);
    }
    const status = await done.promise;
    return { id: threadId, text, exit: status === 'completed' ? 0 : 1, usage, firstTextMs, skillListed, steerAccepted };
  } finally { clearTimeout(timeout); rpc.close(); }
}

async function probe(id) {
  const root = mkdir(join(run, id));
  const cwd = mkdir(join(root, 'main')), other = mkdir(join(root, 'task'));
  // Keep discovery within this disposable project, including when run inside the source checkout.
  for (const dir of [cwd, other]) execFileSync('git', ['init', '--quiet', dir], { windowsHide: true });
  const stamp = nonce(), skillWord = nonce(), word = nonce();
  const stampPath = join(root, 'stamp'), audit = join(root, 'mcp-methods');
  writeFileSync(stampPath, stamp);
  const stampArgs = [join(here, 's0-mcp.mjs'), stampPath, audit];
  const skillRoot = mkdir(join(cwd, '.agents/skills'));
  const skillPath = join(mkdir(join(skillRoot, 'studio-s0-probe')), 'SKILL.md');
  writeFileSync(skillPath, ['---', 'name: studio-s0-probe', 'description: Return a harmless test skill word.',
    '---', 'The test skill word is ' + skillWord + '. When invoked as a slash command, return only this word.'].join('\n'));
  const config = { 'features.shell_tool': false, 'features.apps': false, 'features.plugins': false };
  const driver = id === 'codex' ? null : providers[id]({ useDesktopAccount: true });
  const patch = join(root, 'mount.yml');
  const state = mkdir(join(root, 'sessions'));
  writeFileSync(patch, [
    readFileSync(resolve(here, '../../Tools/StudioCliAgents/dsh-account.yml'), 'utf8').trimEnd(),
    '- id: session-persistence-jsonl', '  config:', '    root: ' + quote(state),
    '- insert:', '    - id: s0-mcp', '      name: "@deepseek-ai/dsh-mcp-client"', '      config:',
    '        serverName: studios0', '        transport: stdio', '        command: ' + quote(process.execPath),
    '        args: ' + quote(stampArgs),
    '- id: skill-filesystem', '  config:', '    includeDefaultRoots: false', '    customSkillDirs: ' + quote([skillRoot]),
  ].join('\n'));
  const agySettings = join(root, 'settings.json');
  writeFileSync(agySettings, quote({ mcpServers: { studios0: { command: process.execPath, args: stampArgs } } }));
  let sessionSettingsAccepted;
  if (id === 'antigravity') {
    const check = await streamTurn(driver, [...driver.args, '--settings', agySettings], cwd,
      'Return OK without tools.');
    sessionSettingsAccepted = check.exit === 0;
  }
  const invoke = (dir, previous, prompt, steer = false) => {
    if (id === 'codex') return codexTurn({ stampArgs, config, skillPath }, dir, previous, prompt, steer);
    if (id === 'dsh') {
      const args = [...driver.args.slice(0, -1), '--json'];
      args[args.indexOf('--patch') + 1] = patch;
      if (previous) args.push('--session-id', previous);
      return streamTurn(driver, [...args, '-'], dir, prompt);
    }
    const args = [...driver.args, '--print-timeout', '75s'];
    if (sessionSettingsAccepted) args.push('--settings', agySettings);
    if (previous) args.push('--conversation', previous);
    return streamTurn(driver, args, dir, prompt);
  };
  const first = await invoke(cwd, null, 'Remember this one test word: ' + word + '. Repeat it exactly, without tools.');
  const resumed = first.exit === 0 && first.id ? await invoke(cwd, first.id, recall) : null;
  const fresh = await invoke(other, null, recall, true);
  const mount = id === 'antigravity' ? null : await invoke(cwd, null,
    'Call studios0 probe_stamp. Read the studio-s0-probe skill if available. Reply with only the returned stamp and skill word. Do not use shell.');
  let skillCommand;
  if (id === 'antigravity') {
    const input = '/studio-s0-probe';
    const args = driver.args.filter(arg => arg !== '--disable-slash-commands');
    const control = await streamTurn(driver, driver.args, cwd, input);
    const enabled = await streamTurn(driver, args, cwd, input);
    skillCommand = { disabledMatched: control.exit === 0 && control.text.trim() === skillWord,
      enabledMatched: enabled.exit === 0 && enabled.text.trim() === skillWord };
  }
  const methods = existsSync(audit) ? readFileSync(audit, 'utf8').trim().split(/\r?\n/) : [];
  return { id, freshExit: fresh.exit, firstExit: first.exit, resumedExit: resumed?.exit,
    firstAnswered: first.text.includes(word), resumedRecall: !!resumed?.text.includes(word),
    resumedSameId: !!first.id && resumed?.id === first.id, freshIsolated: fresh.exit === 0 && !!first.id &&
      !!fresh.id && fresh.id !== first.id && fresh.text.trim().includes('NONE') && !fresh.text.includes(word),
    mcpListed: methods.includes('tools/list'), mcpCalled: methods.includes('tools/call') && !!mount?.text.includes(stamp),
    sessionSettingsAccepted, skillListed: first.skillListed, skillLoaded: mount?.text.includes(skillWord),
    skillCommand, steerAccepted: fresh.steerAccepted,
    usage: [first.usage, resumed?.usage, fresh.usage], firstTextMs: [first.firstTextMs, resumed?.firstTextMs, fresh.firstTextMs] };
}

const results = await Promise.all(ids.map(async id => {
  try { return await probe(id); }
  catch (e) { return { id, error: /^[a-z_]+$/.test(e.message) ? e.message : 'probe_failed', code: e.code }; }
}));
console.log(JSON.stringify(results, null, 2));
writeFileSync(join(run, 'results.json'), JSON.stringify(results, null, 2));
if (results.some(r => !r.firstAnswered || !r.resumedRecall || !r.resumedSameId || !r.freshIsolated ||
    (r.id === 'antigravity' ? !r.skillCommand?.enabledMatched : !r.mcpCalled))) process.exitCode = 1;
