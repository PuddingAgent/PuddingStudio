using Microsoft.EntityFrameworkCore;
using PuddingPlatform.Data;

namespace PuddingPlatform.Services.Mobile;

public static class MobileSchema
{
    public static Task EnsureAsync(PlatformDbContext db, CancellationToken ct = default) =>
        db.Database.ExecuteSqlRawAsync("""
        CREATE TABLE IF NOT EXISTS mobile_device_enrollments(
          enrollment_id TEXT PRIMARY KEY, user_id TEXT NOT NULL, workspace_id TEXT, challenge TEXT NOT NULL,
          status TEXT NOT NULL, verification_code TEXT, poll_token_hash TEXT, key_algorithm TEXT,
          device_name TEXT, platform TEXT, app_version TEXT, device_public_key_b64 TEXT, key_fingerprint TEXT,
          issued_device_id TEXT, issued_payload_json TEXT, expires_at_utc TEXT NOT NULL,
          created_at_utc TEXT NOT NULL, updated_at_utc TEXT NOT NULL);
        CREATE TABLE IF NOT EXISTS mobile_devices(
          device_id TEXT PRIMARY KEY, user_id TEXT NOT NULL, device_name TEXT NOT NULL, platform TEXT NOT NULL,
          app_version TEXT, key_algorithm TEXT NOT NULL, device_public_key_b64 TEXT NOT NULL, key_fingerprint TEXT NOT NULL,
          status TEXT NOT NULL, last_seen_at_utc TEXT, last_ip TEXT, created_at_utc TEXT NOT NULL,
          revoked_at_utc TEXT, revoked_by TEXT);
        CREATE INDEX IF NOT EXISTS mobile_by_user ON mobile_devices(user_id,status);
        CREATE TABLE IF NOT EXISTS mobile_qr_login_devices(
          device_id TEXT PRIMARY KEY REFERENCES mobile_devices(device_id) ON DELETE CASCADE,
          enabled_at_utc TEXT NOT NULL);
        CREATE TABLE IF NOT EXISTS mobile_refresh_tokens(
          token_id TEXT PRIMARY KEY, device_id TEXT NOT NULL, user_id TEXT NOT NULL, family_id TEXT NOT NULL,
          token_hash TEXT UNIQUE NOT NULL, used_at_utc TEXT, revoked_at_utc TEXT, expires_at_utc TEXT NOT NULL,
          created_at_utc TEXT NOT NULL);
        CREATE INDEX IF NOT EXISTS mobile_by_family ON mobile_refresh_tokens(device_id,family_id,used_at_utc);
        CREATE TABLE IF NOT EXISTS mobile_qr_logins(
          login_id TEXT PRIMARY KEY, challenge TEXT NOT NULL, status TEXT NOT NULL, client_ip TEXT, user_agent TEXT,
          poll_token_hash TEXT NOT NULL, confirmed_user_id TEXT, confirmed_device_id TEXT,
          expires_at_utc TEXT NOT NULL, created_at_utc TEXT NOT NULL);
        CREATE INDEX IF NOT EXISTS mobile_qr_expiry ON mobile_qr_logins(expires_at_utc);
        CREATE TABLE IF NOT EXISTS mobile_policy(id INTEGER PRIMARY KEY CHECK(id=1), policy_json TEXT NOT NULL);
        CREATE TABLE IF NOT EXISTS user_attention_preferences(
          user_id TEXT PRIMARY KEY, preferences_json TEXT NOT NULL, updated_at_utc TEXT NOT NULL);
        CREATE TABLE IF NOT EXISTS tool_approval_leases(
          lease_id TEXT PRIMARY KEY, workspace_id TEXT NOT NULL, user_id TEXT NOT NULL, agent_id TEXT NOT NULL,
          task_id TEXT, tool_name TEXT NOT NULL, scope_pattern TEXT NOT NULL, lease_scope TEXT NOT NULL,
          expires_at_utc TEXT, revoked_at_utc TEXT, created_from_approval_id TEXT NOT NULL, created_at_utc TEXT NOT NULL);
        CREATE INDEX IF NOT EXISTS approval_by_agent ON tool_approval_leases(workspace_id,user_id,agent_id,tool_name);
        CREATE TABLE IF NOT EXISTS tool_approval_hotspots(
          hotspot_id TEXT PRIMARY KEY, workspace_id TEXT NOT NULL, user_id TEXT NOT NULL, tool_name TEXT NOT NULL,
          scope TEXT NOT NULL, manual_approve_count INTEGER NOT NULL, status TEXT NOT NULL, promoted_rule_id TEXT,
          last_occurred_at_utc TEXT NOT NULL, created_at_utc TEXT NOT NULL, UNIQUE(workspace_id,user_id,tool_name,scope));
        CREATE TABLE IF NOT EXISTS tool_approval_idempotency(
          idempotency_key TEXT PRIMARY KEY, approval_id TEXT NOT NULL, session_id TEXT NOT NULL, decision TEXT NOT NULL,
          resolved_by_client TEXT NOT NULL, resolved_at_utc TEXT NOT NULL, workspace_id TEXT NOT NULL,
          user_id TEXT NOT NULL, tool_name TEXT NOT NULL, scope TEXT NOT NULL, UNIQUE(session_id,approval_id));
        CREATE INDEX IF NOT EXISTS approvals_recent ON tool_approval_idempotency(user_id,workspace_id,tool_name,scope,resolved_at_utc);
        """, ct);
}
