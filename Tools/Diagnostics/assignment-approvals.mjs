// Run locally with Node 24. Aggregate only; do not emit arguments, paths, IDs,
// model text or exception messages from the platform database.
import { DatabaseSync } from 'node:sqlite';
import { parseArgs } from 'node:util';
import { assignmentCommand } from '../StudioCliAgents/codex-turn.mjs';

const count = (map, key) => { map[key] = (map[key] ?? 0) + 1; };
const label = (value, allowed) => allowed.includes(value) ? value : 'other';

function family(command, category) {
  if (category !== 'shell') return label(category, ['write', 'read', 'list', 'network']);
  if (!command) return 'unidentified';
  const verb = command.trim().toLowerCase().split(/\s+/, 2);
  if (verb[0] === 'git') return 'git ' + label(verb[1],
    ['status', 'commit', 'push', 'add', 'branch', 'diff', 'show', 'log', 'rev-parse', 'ls-files']);
  return label(verb[0], ['get-content', 'get-location', 'get-command', 'get-childitem', 'test-path',
    'select-string', 'rg', 'dotnet', 'pnpm', 'npm', 'node', 'python', 'py', 'remove-item']);
}

export function summarize(rows) {
  const report = { decisions: 0, allowed: 0, denied: 0, deniedTurns: 0, repeatedDenials: 0,
    byVersion: {}, byAccess: {}, byCommand: {}, byDenial: {}, timed: 0, p95Ms: null };
  const denied = new Set(), turns = new Set(), times = [];
  for (const row of rows) {
    const d = JSON.parse(row.payload);
    if (d.origin !== 'TaskAssignment' || !['allow_once', 'deny'].includes(d.decision)) continue;
    let original;
    try { original = JSON.parse(row.args).command; } catch { /* Some drivers have no matching request. */ }
    const command = assignmentCommand(original);
    const group = family(command ?? d.command, d.category);
    const bucket = d.decision === 'deny' ? 'denied' : 'allowed';
    report.decisions++;
    report[bucket]++;
    count(report.byVersion, (d.policyVersion === 1 ? 'v1' : 'legacy') + '.' + bucket);
    count(report.byAccess, label(d.accessMode, ['auto', 'full', 'fullTemporary']) + '.' + bucket);
    count(report.byCommand, group + '.' + bucket);
    if (Number.isFinite(d.durationMs) && d.durationMs >= 0) times.push(d.durationMs);
    if (bucket === 'denied') {
      const source = label(d.source, ['firewall', 'assignment', 'timeout', 'unavailable', 'revoked']);
      const gate = label(d.disposition ?? d.gate, ['Mode', 'Session', 'Capability', 'Authorization', 'Sandbox',
        'Workspace', 'Resource', 'State', 'Denied', 'NeedHuman', 'DeferredDependency']);
      count(report.byDenial, source === 'firewall' ? gate : source);
      turns.add(row.turn_id);
      if (command && d.category === 'shell') {
        const key = JSON.stringify([row.turn_id, d.targetPath, command]);
        if (denied.has(key)) report.repeatedDenials++;
        denied.add(key);
      }
    }
  }
  times.sort((a,b) => a-b);
  report.deniedTurns = turns.size;
  report.timed = times.length;
  if (times.length) report.p95Ms = times[Math.ceil(times.length * 0.95)-1];
  return report;
}

export function audit(file, workspace, days, now = Date.now()) {
  if (!file || !workspace || !Number.isInteger(days) || days < 1 || days > 90)
    throw new Error('请指定 --db 文件、--workspace 工作区和 1 至 90 的 --days 天数。');
  const db = new DatabaseSync(file, { readOnly: true });
  const from = new Date(now - days * 86400000).toISOString(), to = new Date(now).toISOString();
  try {
    db.exec('PRAGMA query_only=ON; PRAGMA busy_timeout=2500');
    // Include older decisions, which stored the original command only on tool.call.requested.
    // Match by execution and call, never by adjacent event sequence.
    const rows = db.prepare(`
      SELECT d.turn_id, d.payload, (
        SELECT json_extract(r.payload,'$.arguments') FROM conversation_events r
        WHERE r.turn_id=d.turn_id AND r.type='tool.call.requested' AND r.run_id=d.run_id
          AND r.workspace_id=d.workspace_id AND r.conversation_id=d.conversation_id
          AND json_extract(r.payload,'$.toolCallId')=json_extract(d.payload,'$.toolCallId')
        LIMIT 1) AS args
      FROM conversation_events d
      WHERE d.committed_at>=? AND d.committed_at<? AND d.workspace_id=?
        AND d.type='cli.tool.decision' AND json_extract(d.payload,'$.origin')='TaskAssignment'
      ORDER BY d.committed_at`).iterate(from, to, workspace);
    return { from, to, ...summarize(rows) };
  } finally { db.close(); }
}

if (import.meta.main) {
  const { values } = parseArgs({ options: {
    db: { type: 'string' }, workspace: { type: 'string', default: 'default' }, days: { type: 'string', default: '7' },
  } });
  console.log(JSON.stringify(audit(values.db, values.workspace, Number(values.days)), null, 2));
}
