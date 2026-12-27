import test from 'node:test';
import assert from 'node:assert/strict';
import { DatabaseSync } from 'node:sqlite';
import { mkdtempSync, rmSync } from 'node:fs';
import { tmpdir } from 'node:os';
import { join } from 'node:path';
import { audit } from '../../Tools/Diagnostics/assignment-approvals.mjs';

test('assignment audit isolates calls, versions and time window without returning arguments', t => {
  const dir = mkdtempSync(join(tmpdir(), 'approval-report-'));
  t.after(() => rmSync(dir, { recursive: true, force: true }));
  const file = join(dir, 'events.db');
  const db = new DatabaseSync(file);
  db.exec('CREATE TABLE conversation_events(workspace_id,conversation_id,turn_id,run_id,type,committed_at,payload)');
  const insert = db.prepare('INSERT INTO conversation_events VALUES(?,?,?,?,?,?,?)');
  const now = Date.now();
  const add = (type, body, workspace = 'ws', time = now - 1000, run = 'run') =>
    insert.run(workspace, 'private', 'turn', run, type, new Date(time).toISOString(), JSON.stringify(body));
  const deny = { origin: 'TaskAssignment', category: 'shell', decision: 'deny', targetPath: 'private', toolCallId: 'a' };
  add('tool.call.requested', { toolCallId: 'a', arguments: '{"command":"git push"}' }, 'ws', now-1000, 'other');
  for (const toolCallId of ['a','b']) {
    add('tool.call.requested', {toolCallId, arguments: JSON.stringify({command:"pwsh -Command 'rg secret src'"})});
    add('cli.tool.decision', {...deny, toolCallId});
  }
  add('cli.tool.decision', { ...deny, policyVersion: 1, durationMs: 5, toolCallId: 'c',
    accessMode: 'auto', source: 'firewall', disposition: 'DeferredDependency' });
  add('cli.tool.decision', { ...deny, policyVersion: 1, durationMs: 24, toolCallId: 'd',
    decision: 'allow_once', command: 'git status', accessMode: 'fullTemporary' });
  add('cli.tool.decision', deny, 'outside');
  add('cli.tool.decision', deny, 'ws', now - 86400001);
  add('cli.tool.decision', { ...deny, origin: 'UserChat' });
  db.close();
  const report = audit(file, 'ws', 1, now);
  assert.equal(report.decisions, 4);
  assert.equal(report.repeatedDenials, 1);
  assert.equal(report.byCommand['rg.denied'], 2);
  assert.equal(report.byVersion['legacy.denied'], 2);
  assert.equal(report.byAccess['fullTemporary.allowed'], 1);
  assert.equal(report.byDenial.DeferredDependency, 1);
  assert.equal(report.p95Ms, 24);
  assert.doesNotMatch(JSON.stringify(report), /private|secret/);
  assert.throws(() => audit(file, 'ws', 0));
});
