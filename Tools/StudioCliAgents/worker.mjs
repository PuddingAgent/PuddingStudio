import { DatabaseSync } from 'node:sqlite';
import { setTimeout as delay } from 'node:timers/promises';

// An exclusive SQLite connection also releases the single-worker lock after a process crash.
export function openJournal(file) {
  const db = new DatabaseSync(file);
  try {
    db.exec(`PRAGMA locking_mode=EXCLUSIVE;
      BEGIN EXCLUSIVE;
      CREATE TABLE IF NOT EXISTS checkpoint (
        id INTEGER PRIMARY KEY CHECK(id=1), cursor INTEGER NOT NULL, pending_id TEXT, result TEXT);
      INSERT OR IGNORE INTO checkpoint(id,cursor) VALUES(1,0);
      COMMIT;`);
    return {
      read: () => db.prepare('SELECT cursor,pending_id,result FROM checkpoint WHERE id=1').get(),
      start: id => db.prepare('UPDATE checkpoint SET pending_id=?,result=NULL WHERE id=1').run(id),
      save: result => db.prepare('UPDATE checkpoint SET result=? WHERE id=1').run(JSON.stringify(result)),
      advance: sequence => db.prepare('UPDATE checkpoint SET cursor=?,pending_id=NULL,result=NULL WHERE id=1').run(sequence),
      close: () => db.close(),
    };
  } catch (error) { db.close(); throw error; }
}

export async function deliver(item, journal, respond, settle, signal) {
  signal.throwIfAborted();
  const state = journal.read();
  if (item.sequence <= state.cursor) return;
  if (state.pending_id && state.pending_id !== item.messageId)
    throw new Error('cli.checkpoint_mismatch');
  if (item.kind !== 'delegation') { journal.advance(item.sequence); return; }
  const result = await recoverReceipt(item.messageId, journal, respond, item.text, signal,
    item.fromKind !== 'user' || !item.conversationId ? 'cli.unsupported_sender' : null);
  signal.throwIfAborted();
  await settle(item.messageId, result);
  journal.advance(item.sequence);
}

// Both transports claim before execution and persist the result before acknowledgement.
export async function recoverReceipt(id, journal, respond, text, signal, rejection = null) {
  const state = journal.read();
  if (state.pending_id && state.pending_id !== id) throw new Error('cli.checkpoint_mismatch');
  let result;
  if (state.result) result = JSON.parse(state.result);
  else {
    // The CLI cannot prove whether a turn survived process loss. Report interruption once.
    let reason = state.pending_id ? 'cli.interrupted' : rejection;
    journal.start(id);
    if (!reason) {
      try {
        const reply = await respond(text, signal);
        result = { state: 'completed', text: reply, turnId: id };
      } catch (error) {
        reason = /^cli\.[a-z0-9_]+$/.test(error.message) ? error.message : 'cli.execution_failed';
        if (error.diagnostic) result = { state: 'failed', reason, diagnostic: error.diagnostic, turnId: id };
      }
    }
    if (reason) result ??= { state: 'failed', reason, turnId: id };
    journal.save(result);
  }
  return result;
}

// Renew independently of inbox polling and long model turns. Losing ownership cancels the local turn.
export async function serveLease(bus, lease, journal, respond, signal) {
  const end = new AbortController();
  const active = AbortSignal.any([signal, end.signal]);
  let expiryTimer;
  function scheduleExpiry(expiresAtUtc) {
    const remaining = Date.parse(expiresAtUtc) - Date.now();
    if (!Number.isFinite(remaining) || remaining <= 0) throw new Error('cli.lease_expired');
    clearTimeout(expiryTimer);
    expiryTimer = setTimeout(() => end.abort(new Error('cli.lease_expired')), remaining);
    return Math.max(20, Math.floor(remaining / 3));
  }
  async function heartbeat() {
    let interval = scheduleExpiry(lease.expiresAtUtc);
    while (!active.aborted) {
      await delay(interval, null, { signal: active });
      try {
        const renewed = await bus.renew(lease.leaseId);
        interval = scheduleExpiry(renewed.expiresAtUtc);
      } catch (error) {
        if ((error.status && error.status < 500) || error.message === 'cli.lease_expired') throw error;
        interval = Math.min(1000, interval); // Retry transport failures while the current lease is valid.
      }
    }
  }
  const renewal = heartbeat().catch(error => { if (!active.aborted) end.abort(error); });
  try {
    while (!active.aborted) {
      const page = await bus.inbox(lease.leaseId, journal.read().cursor);
      for (const item of page.items)
        await deliver(item, journal, respond, (id, result) => bus.settle(lease.leaseId, id, result), active);
      if (!page.items.length) await delay(1000, null, { signal: active });
    }
    if (end.signal.aborted && !signal.aborted) throw end.signal.reason;
  } catch (error) {
    if (end.signal.aborted && !signal.aborted) throw end.signal.reason;
    throw error;
  } finally { end.abort(); await renewal; clearTimeout(expiryTimer); }
}
