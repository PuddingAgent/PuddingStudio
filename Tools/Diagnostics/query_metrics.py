#!/usr/bin/env python3
"""Read-only SQLite and Harness metrics for Pudding diagnostics (stdlib only)."""

from __future__ import annotations

import argparse
import hashlib
import json
import sqlite3
import sys
from collections import defaultdict
from contextlib import closing
from datetime import UTC, date, datetime, time, timedelta, timezone
from pathlib import Path
from typing import Any, Iterable

from pudding_paths import resolve_data_paths

DEFAULT_DB = resolve_data_paths().platform_db_file()


def _connect_readonly(db_path: str | Path) -> sqlite3.Connection:
    path = Path(db_path).resolve()
    if not path.is_file():
        raise FileNotFoundError(f"SQLite database not found: {path}")
    # as_uri escapes reserved characters, including '#' and '?' in filenames.
    conn = sqlite3.connect(f"{path.as_uri()}?mode=ro", uri=True)
    conn.row_factory = sqlite3.Row
    return conn


def _lookback(column: str, days: int, *, sep: str = "T", **filters: str | None) -> tuple[str, list]:
    """Only internal column names are interpolated. Bind all input values."""
    clauses, args = [], []
    if days > 0:
        end = datetime.now(UTC)
        start = end - timedelta(days=days)
        # .NET round-trip UTC text uses T, EF DateTimeOffset uses a space.
        clauses.append(f"{column} >= ? AND {column} < ?")
        args.extend([start.isoformat(sep), end.isoformat(sep)])
    for key, value in filters.items():
        if value:
            # Low-cardinality filters otherwise make SQLite scan the entire
            # component/category index. Keep session lookups selective.
            condition = f"{key} = ?"
            if days > 0 and key not in ("session_id", "SessionId"):
                condition = f"likely({condition})"
            clauses.append(condition)
            args.append(value)
    return ("WHERE " + " AND ".join(clauses) if clauses else ""), args


def table_exists(conn: sqlite3.Connection, table_name: str) -> bool:
    row = conn.execute(
        "select 1 from sqlite_master where type='table' and name=?",
        (table_name,),
    ).fetchone()
    return row is not None


def query_tool_usage(
    db_path: str | Path = DEFAULT_DB,
    *,
    days: int = 7,
    session_id: str | None = None,
) -> list[dict[str, Any]]:
    metrics = _load_telemetry_metrics(
        db_path,
        days=days,
        session_id=session_id,
        category="tool",
    )
    metrics = [
        row for row in metrics
        if row.get("name") in ("tool.call", "tool.execution")
    ]
    if metrics:
        return _summarize_tool_metrics(metrics)

    activities = _load_runtime_activities(
        db_path,
        days=days,
        session_id=session_id,
        component="tool_runner",
        operation="execute_tool",
    )

    grouped: dict[str, list[dict[str, Any]]] = defaultdict(list)
    for row in activities:
        metadata = row.get("metadata") or {}
        tool_name = metadata.get("tool_name") or "unknown"
        grouped[str(tool_name)].append(row)

    result = []
    for tool_name, rows in sorted(grouped.items()):
        durations = [_int_or_none(row.get("durationMs")) for row in rows]
        durations = [value for value in durations if value is not None]
        success_count = sum(1 for row in rows if row.get("status") == "succeeded")
        failure_count = sum(1 for row in rows if row.get("status") == "failed")
        result.append({
            "toolName": tool_name,
            "calls": len(rows),
            "success": success_count,
            "failed": failure_count,
            "successRate": _safe_ratio(success_count, len(rows)),
            "avgDurationMs": _avg(durations),
            "p95DurationMs": _percentile(durations, 95),
            "maxDurationMs": max(durations) if durations else None,
            "avgFailuresBeforeSuccess": _avg_failures_before_success(rows),
            "lastError": _last_error(rows),
        })
    return result


def query_tool_output_stats(
    db_path: str | Path = DEFAULT_DB,
    *,
    days: int = 7,
    session_id: str | None = None,
    min_chars: int = 0,
    limit: int = 50,
) -> list[dict[str, Any]]:
    metrics = _load_telemetry_metrics(
        db_path,
        days=days,
        session_id=session_id,
        category="tool",
    )
    rows = []
    for row in metrics:
        if row.get("name") not in ("tool.call", "tool.execution"):
            continue
        dimensions = row.get("dimensions") or {}
        output_chars = _int_or_zero(dimensions.get("output_char_count") or dimensions.get("output_length"))
        error_chars = _int_or_zero(dimensions.get("error_char_count") or dimensions.get("error_length"))
        total_chars = _int_or_zero(dimensions.get("total_text_char_count")) or output_chars + error_chars
        if total_chars < min_chars:
            continue
        rows.append({
            "metricId": row.get("metricId"),
            "timestamp": row.get("timestamp"),
            "sessionId": row.get("sessionId"),
            "workspaceId": row.get("workspaceId"),
            "toolName": dimensions.get("tool_name") or "unknown",
            "status": row.get("status"),
            "durationMs": row.get("durationMs"),
            "outputChars": output_chars,
            "outputLines": _int_or_zero(dimensions.get("output_line_count")),
            "errorChars": error_chars,
            "errorLines": _int_or_zero(dimensions.get("error_line_count")),
            "totalTextChars": total_chars,
            "totalTextLines": _int_or_zero(dimensions.get("total_text_line_count")),
            "outputSizeLevel": dimensions.get("output_size_level") or "unknown",
            "toolStage": dimensions.get("tool_stage"),
            "errorCode": row.get("errorCode"),
            "errorMessage": row.get("errorMessage"),
        })
    rows.sort(key=lambda item: (item["totalTextChars"], item.get("durationMs") or 0), reverse=True)
    return rows[:limit]


def query_llm_latency(
    db_path: str | Path = DEFAULT_DB,
    *,
    days: int = 7,
    session_id: str | None = None,
) -> list[dict[str, Any]]:
    metrics = _load_telemetry_metrics(
        db_path,
        days=days,
        session_id=session_id,
        category="llm",
    )
    activities = _load_runtime_activities(
        db_path,
        days=days,
        session_id=session_id,
        component="llm_gateway",
    )
    token_rows = _load_token_usage_events(db_path, days=days, session_id=session_id)

    grouped: dict[tuple[str, str], list[dict[str, Any]]] = defaultdict(list)
    for row in activities:
        metadata = row.get("metadata") or {}
        provider = metadata.get("provider_id") or metadata.get("endpoint") or "unknown"
        model = metadata.get("model") or "unknown"
        grouped[(str(provider), str(model))].append(row)

    token_grouped: dict[tuple[str, str], list[dict[str, Any]]] = defaultdict(list)
    for row in token_rows:
        token_grouped[(row.get("ProviderId") or "unknown", row.get("ModelId") or "unknown")].append(row)

    if metrics:
        grouped.clear()
        for row in metrics:
            dimensions = row.get("dimensions") or {}
            provider = dimensions.get("provider_id") or dimensions.get("endpoint") or "unknown"
            model = dimensions.get("model") or "unknown"
            grouped[(str(provider), str(model))].append(row)

    keys = set(grouped) | set(token_grouped)
    result = []
    for provider, model in sorted(keys):
        rows = grouped.get((provider, model), [])
        durations = [_int_or_none(row.get("durationMs")) for row in rows]
        durations = [value for value in durations if value is not None]
        successes = sum(1 for row in rows if row.get("status") == "succeeded")
        failures = sum(1 for row in rows if row.get("status") == "failed")
        usage_rows = token_grouped.get((provider, model), [])
        result.append({
            "provider": provider,
            "model": model,
            "calls": len(rows),
            "success": successes,
            "failed": failures,
            "successRate": _safe_ratio(successes, len(rows)),
            "avgDurationMs": _avg(durations),
            "p95DurationMs": _percentile(durations, 95),
            "maxDurationMs": max(durations) if durations else None,
            "tokenEvents": len(usage_rows),
            "promptTokens": sum(_int_or_zero(row.get("PromptTokens")) for row in usage_rows),
            "completionTokens": sum(_int_or_zero(row.get("CompletionTokens")) for row in usage_rows),
            "totalTokens": sum(_int_or_zero(row.get("TotalTokens")) for row in usage_rows),
            "totalCost": _sum_decimal_text(row.get("TotalCost") for row in usage_rows),
        })
    return result


def query_cache_hit_rate(
    db_path: str | Path = DEFAULT_DB,
    *,
    days: int = 30,
    session_id: str | None = None,
) -> list[dict[str, Any]]:
    rows = _load_token_usage_events(db_path, days=days, session_id=session_id)
    grouped: dict[tuple[str, str, str], list[dict[str, Any]]] = defaultdict(list)
    for row in rows:
        provider = row.get("ProviderId") or "unknown"
        model = row.get("ModelId") or "unknown"
        prefix = row.get("PrefixHash") or "no-prefix"
        grouped[(provider, model, prefix)].append(row)

    result = []
    for (provider, model, prefix), items in sorted(grouped.items()):
        hit = sum(_int_or_zero(row.get("CacheHitTokens")) for row in items)
        miss = sum(_int_or_zero(row.get("CacheMissTokens")) for row in items)
        eligible = sum(_int_or_zero(row.get("CacheEligibleTokens")) for row in items)
        result.append({
            "provider": provider,
            "model": model,
            "prefixHash": prefix,
            "events": len(items),
            "cacheHitTokens": hit,
            "cacheMissTokens": miss,
            "cacheEligibleTokens": eligible,
            "hitRate": _safe_ratio(hit, eligible),
            "totalTokens": sum(_int_or_zero(row.get("TotalTokens")) for row in items),
            "totalCost": _sum_decimal_text(row.get("TotalCost") for row in items),
            "firstChangeReason": _first_present(row.get("PrefixChangeReason") for row in items),
        })
    return result


def query_context_layer_stats(
    db_path: str | Path = DEFAULT_DB,
    *,
    days: int = 30,
    session_id: str | None = None,
    provider_id: str | None = None,
    model_id: str | None = None,
) -> list[dict[str, Any]]:
    rows = _load_context_layer_events(
        db_path,
        days=days,
        session_id=session_id,
        provider_id=provider_id,
        model_id=model_id,
    )
    total_layer_tokens = sum(_int_or_zero(row.get("token_count")) for row in rows)
    grouped: dict[str, list[dict[str, Any]]] = defaultdict(list)
    for row in rows:
        grouped[row.get("layer_name") or "unknown"].append(row)

    result = []
    for layer_name, items in sorted(
        grouped.items(),
        key=lambda pair: (
            min(_int_or_zero(row.get("layer_order")) for row in pair[1]),
            pair[0],
        ),
    ):
        tokens = [_int_or_zero(row.get("token_count")) for row in items]
        hit_rates = [
            float(row.get("estimated_cache_hit_rate"))
            for row in items
            if row.get("estimated_cache_hit_rate") not in (None, "")
        ]
        hit_tokens = sum(_int_or_zero(row.get("estimated_cache_hit_tokens")) for row in items)
        miss_tokens = sum(_int_or_zero(row.get("estimated_cache_miss_tokens")) for row in items)
        changed = sum(1 for row in items if _boolish(row.get("is_changed")))
        change_reasons: dict[str, int] = defaultdict(int)
        for row in items:
            reason = row.get("change_reason")
            if reason:
                change_reasons[str(reason)] += 1
        result.append({
            "layerName": layer_name,
            "layerOrder": min(_int_or_zero(row.get("layer_order")) for row in items),
            "layerRole": _first_present(row.get("layer_role") for row in items),
            "calls": len(items),
            "tokenCount": sum(tokens),
            "tokenShare": _safe_ratio(sum(tokens), total_layer_tokens),
            "avgTokens": _avg(tokens),
            "medianTokens": _median_number(tokens),
            "p95Tokens": _percentile(tokens, 95),
            "estimatedHitTokens": hit_tokens,
            "estimatedMissTokens": miss_tokens,
            "avgCacheHitRate": _avg_float(hit_rates),
            "medianCacheHitRate": _median_number(hit_rates),
            "changeCount": changed,
            "changeRate": _safe_ratio(changed, len(items)),
            "distinctHashes": len({row.get("content_hash") for row in items if row.get("content_hash")}),
            "changeReasons": dict(sorted(change_reasons.items())),
        })
    return result


def query_session_efficiency(
    db_path: str | Path = DEFAULT_DB,
    *,
    session_id: str | None = None,
    days: int = 7,
    limit: int = 50,
) -> list[dict[str, Any]]:
    events = _load_session_events(db_path, days=days, session_id=session_id, limit=100000)
    activities = _load_runtime_activities(db_path, days=days, session_id=session_id)
    metrics = _load_telemetry_metrics(db_path, days=days, session_id=session_id)
    token_rows = _load_token_usage_events(db_path, days=days, session_id=session_id)

    sessions = sorted({row.get("sessionId") for row in events + activities + metrics + token_rows if row.get("sessionId")})
    if session_id and session_id not in sessions:
        sessions.append(session_id)

    result = []
    for sid in sessions[:limit]:
        session_events = [row for row in events if row.get("sessionId") == sid]
        session_activities = [row for row in activities if row.get("sessionId") == sid]
        session_metrics = [row for row in metrics if row.get("sessionId") == sid]
        session_tokens = [row for row in token_rows if row.get("SessionId") == sid]
        timestamps = (
            [row.get("timestamp") for row in session_events]
            + [row.get("timestamp") for row in session_activities]
            + [row.get("timestamp") for row in session_metrics]
        )
        timestamps = [value for value in timestamps if value]
        started = min(timestamps) if timestamps else None
        ended = max(timestamps) if timestamps else None
        duration = _duration_ms(started, ended)
        delta_chars = sum(_payload_text_length(row.get("payload")) for row in session_events if row.get("eventType") == "delta")
        thinking_chars = sum(_payload_text_length(row.get("payload")) for row in session_events if row.get("eventType") == "thinking")
        tool_rows = [
            row for row in session_activities
            if row.get("component") == "tool_runner" and row.get("operation") == "execute_tool"
        ]
        tool_metrics = [
            row for row in session_metrics
            if row.get("category") == "tool" and row.get("name") == "tool.call"
        ]
        llm_rows = [row for row in session_activities if row.get("component") == "llm_gateway"]
        llm_metrics = [row for row in session_metrics if row.get("category") == "llm"]
        result.append({
            "sessionId": sid,
            "workspaceId": _first_present(row.get("workspaceId") for row in session_events + session_activities + session_metrics),
            "startedAt": started,
            "endedAt": ended,
            "durationMs": duration,
            "events": len(session_events),
            "deltaChars": delta_chars,
            "thinkingChars": thinking_chars,
            "llmCalls": len(llm_metrics) or len(llm_rows),
            "toolCalls": len(tool_metrics) or len(tool_rows),
            "toolFailures": sum(1 for row in (tool_metrics or tool_rows) if row.get("status") == "failed"),
            "tokens": sum(_int_or_zero(row.get("TotalTokens")) for row in session_tokens),
            "cacheHitRate": _safe_ratio(
                sum(_int_or_zero(row.get("CacheHitTokens")) for row in session_tokens),
                sum(_int_or_zero(row.get("CacheEligibleTokens")) for row in session_tokens),
            ),
            "charsPerSecond": _safe_ratio(delta_chars, duration / 1000 if duration else None),
        })
    result.sort(key=lambda row: row.get("startedAt") or "", reverse=True)
    return result[:limit]


def query_telemetry_summary(
    db_path: str | Path = DEFAULT_DB,
    *,
    days: int = 7,
    session_id: str | None = None,
) -> list[dict[str, Any]]:
    rows = _load_telemetry_metrics(db_path, days=days, session_id=session_id)
    grouped: dict[tuple[str, str, str], list[dict[str, Any]]] = defaultdict(list)
    for row in rows:
        grouped[(row.get("category") or "unknown", row.get("name") or "unknown", row.get("status") or "")].append(row)

    result = []
    for (category, name, status), items in sorted(grouped.items()):
        durations = [_int_or_none(row.get("durationMs")) for row in items]
        durations = [value for value in durations if value is not None]
        result.append({
            "category": category,
            "name": name,
            "status": status,
            "count": len(items),
            "sessions": len({row.get("sessionId") for row in items if row.get("sessionId")}),
            "avgDurationMs": _avg(durations),
            "p95DurationMs": _percentile(durations, 95),
            "maxDurationMs": max(durations) if durations else None,
            "lastError": _last_error(items),
        })
    return result


def query_subconscious_jobs(
    db_path: str | Path = DEFAULT_DB,
    *,
    days: int = 7,
    session_id: str | None = None,
) -> list[dict[str, Any]]:
    rows = _load_telemetry_metrics(
        db_path,
        days=days,
        session_id=session_id,
        category="memory",
    )
    rows = [
        row for row in rows
        if str(row.get("name") or "").startswith("subconscious_job.")
    ]

    grouped: dict[tuple[str, str], list[dict[str, Any]]] = defaultdict(list)
    for row in rows:
        dimensions = row.get("dimensions") or {}
        job_type = dimensions.get("job_type") or "unknown"
        source_hook_name = dimensions.get("source_hook_name") or "unknown"
        grouped[(str(job_type), str(source_hook_name))].append(row)

    result = []
    for (job_type, source_hook_name), items in sorted(grouped.items()):
        names = [str(row.get("name") or "") for row in items]
        enqueued = sum(1 for name in names if name == "subconscious_job.enqueue")
        leases = sum(1 for name in names if name == "subconscious_job.lease")
        completed = sum(1 for name in names if name == "subconscious_job.complete")
        retried = sum(1 for name in names if name == "subconscious_job.retry")
        dead_lettered = sum(1 for name in names if name == "subconscious_job.dead_letter")
        schedule_skips = sum(1 for name in names if name == "subconscious_job.schedule_skip")
        skip_reasons: dict[str, int] = defaultdict(int)
        for row in items:
            skip_reason = (row.get("dimensions") or {}).get("skip_reason")
            if skip_reason:
                skip_reasons[str(skip_reason)] += 1
        job_ids = {
            (row.get("dimensions") or {}).get("job_id")
            for row in items
            if (row.get("dimensions") or {}).get("job_id")
        }
        result.append({
            "jobType": job_type,
            "sourceHookName": source_hook_name,
            "events": len(items),
            "jobs": len(job_ids) or len(items),
            "enqueued": enqueued,
            "leases": leases,
            "completed": completed,
            "retried": retried,
            "deadLettered": dead_lettered,
            "scheduleSkips": schedule_skips,
            "skipReasons": dict(sorted(skip_reasons.items())),
            "sessions": len({row.get("sessionId") for row in items if row.get("sessionId")}),
            "completionRate": _safe_ratio(completed, enqueued),
            "retryRate": _safe_ratio(retried, enqueued),
            "deadLetterRate": _safe_ratio(dead_lettered, enqueued),
            "lastError": _last_error(items),
        })
    return result


def query_event_stats(
    db_path: str | Path = DEFAULT_DB,
    *,
    days: int = 7,
    session_id: str | None = None,
) -> list[dict[str, Any]]:
    rows = _load_session_events(db_path, days=days, session_id=session_id, limit=100000)
    grouped: dict[str, list[dict[str, Any]]] = defaultdict(list)
    for row in rows:
        grouped[row.get("eventType") or "unknown"].append(row)
    return [
        {
            "eventType": event_type,
            "count": len(items),
            "sessions": len({row.get("sessionId") for row in items if row.get("sessionId")}),
        }
        for event_type, items in sorted(grouped.items())
    ]


def _summarize_tool_metrics(metrics: list[dict[str, Any]]) -> list[dict[str, Any]]:
    grouped: dict[str, list[dict[str, Any]]] = defaultdict(list)
    for row in metrics:
        dimensions = row.get("dimensions") or {}
        tool_name = dimensions.get("tool_name") or "unknown"
        grouped[str(tool_name)].append(row)

    result = []
    for tool_name, rows in sorted(grouped.items()):
        durations = [_int_or_none(row.get("durationMs")) for row in rows]
        durations = [value for value in durations if value is not None]
        success_count = sum(1 for row in rows if row.get("status") == "succeeded")
        failure_count = sum(1 for row in rows if row.get("status") == "failed")
        estimated_input_tokens = sum(_int_or_zero((row.get("dimensions") or {}).get("estimated_input_tokens")) for row in rows)
        estimated_output_tokens = sum(_int_or_zero((row.get("dimensions") or {}).get("estimated_output_tokens")) for row in rows)
        output_chars = sum(_int_or_zero((row.get("dimensions") or {}).get("output_char_count") or (row.get("dimensions") or {}).get("output_length")) for row in rows)
        error_chars = sum(_int_or_zero((row.get("dimensions") or {}).get("error_char_count") or (row.get("dimensions") or {}).get("error_length")) for row in rows)
        total_text_chars = sum(_int_or_zero((row.get("dimensions") or {}).get("total_text_char_count")) for row in rows)
        oversized_results = sum(1 for row in rows if ((row.get("dimensions") or {}).get("output_size_level") in ("warning", "critical")))
        result.append({
            "toolName": tool_name,
            "calls": len(rows),
            "success": success_count,
            "failed": failure_count,
            "successRate": _safe_ratio(success_count, len(rows)),
            "avgDurationMs": _avg(durations),
            "p95DurationMs": _percentile(durations, 95),
            "maxDurationMs": max(durations) if durations else None,
            "estimatedInputTokens": estimated_input_tokens,
            "estimatedOutputTokens": estimated_output_tokens,
            "totalOutputChars": output_chars,
            "totalErrorChars": error_chars,
            "totalTextChars": total_text_chars or output_chars + error_chars,
            "oversizedResults": oversized_results,
            "avgFailuresBeforeSuccess": _avg_failures_before_success(rows),
            "lastError": _last_error(rows),
        })
    return result


def _load_telemetry_metrics(
    db_path: str | Path,
    *,
    days: int,
    session_id: str | None = None,
    category: str | None = None,
    name: str | None = None,
) -> list[dict[str, Any]]:
    with closing(_connect_readonly(db_path)) as conn:
        if not table_exists(conn, "telemetry_metric_events"):
            return []
        where, args = _lookback(
            "occurred_at_utc", days, session_id=session_id, category=category, name=name)
        sql = f"""
            select metric_id, trace_id, correlation_id, session_id, workspace_id,
                   execution_id, category, name, status, occurred_at_utc,
                   duration_ms, count_value, numeric_value, unit, severity,
                   summary, dimensions_json, debug_json, error_code, error_message
            from telemetry_metric_events
            {where}
            order by occurred_at_utc asc
        """
        rows = []
        for row in conn.execute(sql, args):
            item = {
                "source": "telemetry_metric",
                "timestamp": row["occurred_at_utc"],
                "metricId": row["metric_id"],
                "traceId": row["trace_id"],
                "correlationId": row["correlation_id"],
                "sessionId": row["session_id"],
                "workspaceId": row["workspace_id"],
                "executionId": row["execution_id"],
                "category": row["category"],
                "name": row["name"],
                "status": row["status"],
                "durationMs": row["duration_ms"],
                "countValue": row["count_value"],
                "numericValue": row["numeric_value"],
                "unit": row["unit"],
                "severity": row["severity"],
                "summary": row["summary"],
                "dimensions": _parse_json(row["dimensions_json"]) or {},
                "debug": _parse_json(row["debug_json"]),
                "errorCode": row["error_code"],
                "errorMessage": row["error_message"],
            }
            rows.append(item)
        return rows


def _load_runtime_activities(
    db_path: str | Path,
    *,
    days: int,
    session_id: str | None = None,
    component: str | None = None,
    operation: str | None = None,
) -> list[dict[str, Any]]:
    with closing(_connect_readonly(db_path)) as conn:
        if not table_exists(conn, "runtime_activity"):
            return []
        where, args = _lookback(
            "started_at_utc", days, session_id=session_id, component=component, operation=operation)
        sql = f"""
            select activity_id, trace_id, correlation_id, session_id, workspace_id,
                   execution_id, component, operation, status, started_at_utc,
                   ended_at_utc, duration_ms, severity, summary, metadata_json,
                   error_code, error_message
            from runtime_activity
            {where}
            order by started_at_utc asc
        """
        rows = []
        for row in conn.execute(sql, args):
            item = {
                "source": "runtime_activity",
                "timestamp": row["started_at_utc"],
                "activityId": row["activity_id"],
                "traceId": row["trace_id"],
                "correlationId": row["correlation_id"],
                "sessionId": row["session_id"],
                "workspaceId": row["workspace_id"],
                "executionId": row["execution_id"],
                "component": row["component"],
                "operation": row["operation"],
                "status": row["status"],
                "durationMs": row["duration_ms"],
                "severity": row["severity"],
                "summary": row["summary"],
                "metadata": _parse_json(row["metadata_json"]) or {},
                "errorCode": row["error_code"],
                "errorMessage": row["error_message"],
            }
            rows.append(item)
        return rows


def _load_session_events(
    db_path: str | Path,
    *,
    days: int,
    session_id: str | None = None,
    limit: int = 100000,
) -> list[dict[str, Any]]:
    with closing(_connect_readonly(db_path)) as conn:
        if not table_exists(conn, "session_event_log"):
            return []
        where, args = _lookback(
            "recorded_at", days, session_id=session_id)
        args.append(limit)
        sql = f"""
            select session_id, workspace_id, sequence_num, event_type, data,
                   recorded_at, trace_id, correlation_id, execution_id,
                   component, operation
            from session_event_log
            {where}
            order by recorded_at asc, sequence_num asc
            limit ?
        """
        rows = []
        for row in conn.execute(sql, args):
            item = {
                "source": "session_event",
                "timestamp": row["recorded_at"],
                "traceId": row["trace_id"],
                "correlationId": row["correlation_id"],
                "sessionId": row["session_id"],
                "workspaceId": row["workspace_id"],
                "executionId": row["execution_id"],
                "component": row["component"],
                "operation": row["operation"],
                "sequenceNum": row["sequence_num"],
                "eventType": row["event_type"],
                "payload": _parse_json(row["data"]),
            }
            rows.append(item)
        return rows


def _load_token_usage_events(
    db_path: str | Path,
    *,
    days: int,
    session_id: str | None = None,
) -> list[dict[str, Any]]:
    with closing(_connect_readonly(db_path)) as conn:
        if not table_exists(conn, "TokenUsageEvents"):
            return []
        where, args = _lookback(
            "OccurredAtUtc", days, sep=" ", SessionId=session_id)
        sql = f"""
            select SourceType, SourceId, WorkspaceId, SessionId, ProviderId, ModelId,
                   OccurredAtUtc, YearMonth, PromptTokens, CompletionTokens,
                   TotalTokens, CacheHitTokens, CacheMissTokens, CacheEligibleTokens,
                   CacheHitRate, InputCost, OutputCost, CacheHitCost, TotalCost,
                   PrefixHash, SystemPromptHash, ToolSpecHash, MemoryHash,
                   FewShotHash, PrefixChangeReason, PrefixMessageCount, PrefixToolCount
            from TokenUsageEvents
            {where}
            order by OccurredAtUtc asc
        """
        rows = []
        for row in conn.execute(sql, args):
            item = dict(row)
            item["sessionId"] = item.get("SessionId")
            item["timestamp"] = item.get("OccurredAtUtc")
            rows.append(item)
        return rows


def _load_context_layer_events(
    db_path: str | Path,
    *,
    days: int,
    session_id: str | None = None,
    provider_id: str | None = None,
    model_id: str | None = None,
) -> list[dict[str, Any]]:
    with closing(_connect_readonly(db_path)) as conn:
        if not table_exists(conn, "context_layer_metric_events"):
            return []
        where, args = _lookback(
            "occurred_at_utc", days, sep=" ", session_id=session_id, provider_id=provider_id, model_id=model_id)
        sql = f"""
            select source_type, source_id, workspace_id, session_id, provider_id,
                   model_id, occurred_at_utc, assembler_version, layout_version,
                   layer_name, layer_order, layer_role, token_count, char_count,
                   content_hash, previous_hash, is_changed, change_reason,
                   starts_at_token, ends_at_token, is_cache_eligible,
                   estimated_cache_hit_tokens, estimated_cache_miss_tokens,
                   estimated_cache_hit_rate, confidence, truncated_tokens,
                   truncated_reason, created_at_utc
            from context_layer_metric_events
            {where}
            order by occurred_at_utc asc, layer_order asc, layer_name asc
        """
        rows = []
        for row in conn.execute(sql, args):
            item = dict(row)
            item["sessionId"] = item.get("session_id")
            item["timestamp"] = item.get("occurred_at_utc")
            rows.append(item)
        return rows


def _parse_datetime(value: str | None) -> datetime | None:
    if not value:
        return None
    try:
        normalized = value.replace("Z", "+00:00")
        parsed = datetime.fromisoformat(normalized)
        if parsed.tzinfo is None:
            parsed = parsed.replace(tzinfo=UTC)
        return parsed.astimezone(UTC)
    except ValueError:
        return None


def _duration_ms(start: str | None, end: str | None) -> int | None:
    start_dt = _parse_datetime(start)
    end_dt = _parse_datetime(end)
    if start_dt is None or end_dt is None:
        return None
    return max(0, int((end_dt - start_dt).total_seconds() * 1000))


def _parse_json(value: str | None) -> Any:
    if not value:
        return None
    try:
        return json.loads(value)
    except json.JSONDecodeError:
        return value


def _payload_text_length(payload: Any) -> int:
    if isinstance(payload, dict):
        for key in ("delta", "text", "reply", "content"):
            value = payload.get(key)
            if isinstance(value, str):
                return len(value)
        return len(json.dumps(payload, ensure_ascii=False, separators=(",", ":")))
    if isinstance(payload, str):
        return len(payload)
    if payload is None:
        return 0
    return len(str(payload))


def _safe_ratio(numerator: float | int | None, denominator: float | int | None) -> float | None:
    if numerator is None or denominator in (None, 0):
        return None
    return round(float(numerator) / float(denominator), 6)


def _avg(values: list[int]) -> int | None:
    if not values:
        return None
    return int(round(sum(values) / len(values)))


def _percentile(values: list[int], percentile: int) -> int | None:
    if not values:
        return None
    ordered = sorted(values)
    index = min(len(ordered) - 1, max(0, round((percentile / 100) * (len(ordered) - 1))))
    return ordered[index]


def _median_number(values: list[int] | list[float]) -> float | int | None:
    if not values:
        return None
    ordered = sorted(values)
    midpoint = len(ordered) // 2
    if len(ordered) % 2 == 1:
        return ordered[midpoint]
    return round((ordered[midpoint - 1] + ordered[midpoint]) / 2, 6)


def _avg_float(values: list[float]) -> float | None:
    if not values:
        return None
    return round(sum(values) / len(values), 6)


def _boolish(value: Any) -> bool:
    if isinstance(value, bool):
        return value
    if isinstance(value, int):
        return value != 0
    if isinstance(value, str):
        return value.strip().lower() in ("1", "true", "yes")
    return False


def _avg_failures_before_success(rows: list[dict[str, Any]]) -> float | None:
    by_session: dict[str, list[dict[str, Any]]] = defaultdict(list)
    for row in rows:
        by_session[row.get("sessionId") or "no-session"].append(row)

    failure_counts = []
    for session_rows in by_session.values():
        pending_failures = 0
        for row in sorted(session_rows, key=lambda item: item.get("timestamp") or ""):
            if row.get("status") == "failed":
                pending_failures += 1
            elif row.get("status") == "succeeded":
                failure_counts.append(pending_failures)
                pending_failures = 0

    if not failure_counts:
        return None
    return round(sum(failure_counts) / len(failure_counts), 3)


def _last_error(rows: list[dict[str, Any]]) -> str | None:
    failed = [row for row in rows if row.get("status") == "failed"]
    if not failed:
        return None
    row = sorted(failed, key=lambda item: item.get("timestamp") or "")[-1]
    return row.get("errorMessage") or row.get("summary")


def _int_or_none(value: Any) -> int | None:
    if value is None or value == "":
        return None
    try:
        return int(value)
    except (TypeError, ValueError):
        return None


def _int_or_zero(value: Any) -> int:
    parsed = _int_or_none(value)
    return parsed if parsed is not None else 0


def _sum_decimal_text(values: Iterable[Any]) -> str:
    total = 0.0
    for value in values:
        if value in (None, ""):
            continue
        try:
            total += float(value)
        except (TypeError, ValueError):
            continue
    return f"{total:.6f}"


def _first_present(values: Iterable[Any]) -> Any:
    for value in values:
        if value not in (None, ""):
            return value
    return None


BJT = timezone(timedelta(hours=8))
CONTROLLER = "default.global_general-assistant.6a8"


def _day_window(day: date, since: str, until: str) -> tuple[datetime, datetime]:
    midnight = datetime.combine(day, time.min, BJT)
    start = datetime.combine(day, datetime.strptime(since, "%H:%M").time(), BJT)
    end = midnight + timedelta(days=1) if until == "24:00" else datetime.combine(
        day, datetime.strptime(until, "%H:%M").time(), BJT)
    if end <= start:
        raise ValueError("需要同一天内的非空时间段，例如 --since 11:30 --until 18:56")
    return start, end


def _harness_turns(directory: Path, start: datetime, end: datetime) -> Iterable[dict]:
    # HarnessTelemetryHook partitions on CompletedAt.UtcDateTime, not local time.
    day = start.astimezone(UTC).date()
    last = (end.astimezone(UTC) - timedelta(microseconds=1)).date()
    while day <= last:
        path = directory / f"harness-{day}.jsonl"
        day += timedelta(days=1)
        if not path.is_file():
            print(f"缺少 {path.name}，Harness 统计可能不完整", file=sys.stderr)
            continue
        with path.open(encoding="utf-8-sig") as stream:
            for number, line in enumerate(stream, 1):
                if not line.strip():
                    continue
                try:
                    turn = json.loads(line)
                    stamp = turn.get("completedAt") if isinstance(turn, dict) else None
                    when = _parse_datetime(stamp) if isinstance(stamp, str) else None
                except json.JSONDecodeError:
                    when = None
                if when is None:
                    print(f"跳过无效记录 {path.name}#{number}", file=sys.stderr)
                elif start <= when < end:
                    yield turn


def _parallel_share(commands: list[sqlite3.Row], start: datetime, end: datetime) -> float | None:
    # Section 2.3 includes idle time in the denominator. Clip overlapping intervals
    # and count distinct agents, even if one agent has multiple concurrent commands.
    left = max(start, start.replace(hour=11, minute=30, second=0, microsecond=0))
    right = min(end, start.replace(hour=16, minute=27, second=0, microsecond=0), datetime.now(BJT))
    if right <= left or not commands:
        return None
    lo, hi = int(left.timestamp() * 1000), int(right.timestamp() * 1000)
    edges = []
    for row in commands:
        a, b = max(lo, row["started_at"]), min(hi, row["completed_at"] or hi)
        if b > a:
            edges.extend([(a, row["agent_instance_id"], 1), (b, row["agent_instance_id"], -1)])
    active = defaultdict(int)
    previous, parallel = lo, 0
    for stamp, agent, delta in sorted(edges):
        if len(active) >= 2:
            parallel += stamp - previous
        active[agent] += delta
        if not active[agent]:
            del active[agent]
        previous = stamp
    return round(100 * parallel / (hi - lo), 3)


def _turn_metrics(turns: Iterable[dict], controller: list[sqlite3.Row]) -> tuple[list[int], list[int]]:
    # Same one-way key as HarnessTurnCollector. Keep the identifiers local.
    sessions = defaultdict(list)
    for command in controller:
        key = hashlib.sha256(command["session_id"].encode()).hexdigest().upper()
        sessions[key].append(command)
    recalls, pure = [], []
    for turn in turns:
        key = turn.get("sessionKey")
        if not isinstance(key, str) or key not in sessions:
            continue
        stages = turn.get("contextStagesMs")
        recall = _int_or_none(stages.get("memory_recall")) if isinstance(stages, dict) else None
        if recall is not None and recall >= 0:
            recalls.append(recall)
        if turn.get("stopReason") != "Done" or turn.get("roundCount") not in (1, 2):
            continue
        allowed = {"sleep", "manage_tasks", "shell", "list_agents", "agent_status"}
        tools = turn.get("tools") or []
        if not isinstance(tools, list) or any(not isinstance(t, dict) or t.get("tool") not in allowed for t in tools):
            continue
        stamp = int(_parse_datetime(turn["completedAt"]).timestamp() * 1000)
        if not any(c["heartbeat"] and c["status"] == "succeeded" and c["completed_at"] is not None
                   and c["started_at"] <= stamp <= c["completed_at"] for c in sessions[key]):
            continue
        durations = [_int_or_none(turn.get(k)) for k in ("contextAssembleMs", "llmPrepareMs", "modelMs", "toolMs")]
        if all(ms is not None and ms >= 0 for ms in durations):
            pure.append(sum(durations) + _int_or_zero(turn.get("compactionMs")))
    return recalls, pure


def _query(conn: sqlite3.Connection, sql: str, params: tuple, explain: bool) -> sqlite3.Cursor:
    if explain:
        for plan in conn.execute("EXPLAIN QUERY PLAN " + sql, params):
            print(plan["detail"], file=sys.stderr)
    return conn.execute(sql, params)


def _merged_cards(conn: sqlite3.Connection, start: datetime, end: datetime, explain: bool) -> list[tuple]:
    # WorkspaceTaskModels: P1=1, TaskCompleted=10, TaskClosed=18. A manual
    # closure alone does not imply acceptance. Its completed_at_utc may be NULL.
    # Match TaskDispatchAdmission.CodingTypes. Task events have no time
    # index, so drive the join from the workspace/status and task indexes.
    sql = """
        SELECT w.priority, w.created_at_utc, max(e.created_at_utc) AS closed
        FROM workspace_tasks w CROSS JOIN task_events e
          ON e.workspace_id = w.workspace_id AND e.task_id = w.task_id
        WHERE e.created_at_utc >= ? AND e.created_at_utc < ?
          AND w.workspace_id = 'default' AND w.status IN (8,11,12)
          AND w.task_type IN ('implementation','coding','feature','bugfix','general')
          AND e.event_type IN (10,18)
          AND (e.decision_code LIKE '%合入%' OR e.decision_code LIKE '%合并%' OR e.decision_code LIKE '%merged%')
          AND e.decision_code NOT LIKE '%未合%' AND e.decision_code NOT LIKE '%未被合%'
          AND e.decision_code NOT LIKE '%not merged%'
        GROUP BY w.status, e.task_id
    """
    bounds = tuple(t.astimezone(UTC).strftime("%Y-%m-%d %H:%M:%S") for t in (start, end))
    cards = []
    for row in _query(conn, sql, bounds, explain):
        created, closed = _parse_datetime(row["created_at_utc"]), _parse_datetime(row["closed"])
        if created and closed and closed >= created:
            cards.append((created.timestamp() * 1000, closed.timestamp() * 1000, row["priority"]))
    return cards


def _controller_metrics(controller: list[sqlite3.Row], cards: list[tuple], transient: set,
                        resumed: list[tuple[int, int]]) -> dict:
    merges, gaps, card_gaps = [], [], []
    pending = 0

    def record_gap(failed_at: int, resumed_at: int) -> None:
        gap = max(0, resumed_at - failed_at)
        gaps.append(gap)
        if any(created <= failed_at <= closed for created, closed, _ in cards):
            card_gaps.append(gap)

    for failed_at, resumed_at in resumed:
        record_gap(failed_at, resumed_at)

    # Commands arrive in start order. Only the same controller session can resume a failure.
    next_start = {}
    for row in reversed(controller):
        sid, start, done = row["session_id"], row["started_at"], row["completed_at"]
        if done is not None and done >= start:
            if row["status"] == "succeeded" and _boolish(row["follow_up"]):
                if sum(start <= closed <= done for _, closed, _ in cards) == 1:
                    merges.append(done - start)
            if row["status"] == "failed" and row["trace_id"] in transient:
                if sid in next_start:
                    record_gap(done, next_start[sid])
                else:
                    pending += 1
        next_start[sid] = start
    return {
        "mergeMs": merges,
        "maxGapMs": max(gaps, default=None),
        "maxCardGapMs": max(card_gaps, default=None),
        "unresolvedFailures": pending,
        "p1CycleMs": [round(b - a) for a, b, priority in cards if priority == 1],
    }


def compare_metrics(db_path: str | Path, directory: Path, start: datetime, end: datetime,
                    *, explain: bool = False) -> dict:
    lo, hi = (int(t.timestamp() * 1000) for t in (start, end))
    bounds = tuple(t.astimezone(UTC).strftime("%Y-%m-%dT%H:%M:%S") for t in (start, end))
    with closing(_connect_readonly(db_path)) as conn:
        commands = list(_query(conn, """
            SELECT agent_instance_id, session_id, trace_id, status, started_at,
                   CASE WHEN completed_at < ? THEN completed_at END AS completed_at,
                   CASE WHEN json_valid(metadata_json) THEN
                       json_extract(metadata_json, '$.heartbeat_seq') IS NOT NULL END AS heartbeat,
                   CASE WHEN json_valid(metadata_json) THEN
                       json_extract(metadata_json, '$.reply_follow_up') END AS follow_up
            FROM chat_execution_commands
            WHERE created_at >= ? AND created_at < ? AND started_at < ?
              AND likely(workspace_id = 'default') AND status IN ('succeeded','failed','cancelled','running')
            ORDER BY started_at
        """, (hi, lo, hi, hi), explain))
        controller = [c for c in commands if c["agent_instance_id"] == CONTROLLER]
        controller_traces = {c["trace_id"] for c in controller if c["trace_id"]}
        interruptions: dict[str, int] = {}
        resumed = []
        ttft = []
        reboots = in_cohort = tool_samples = 0
        traces = {c["trace_id"] for c in commands if c["trace_id"]}
        for row in _query(conn, """
            SELECT trace_id, name, status, occurred_at_utc, duration_ms, dimensions_json
            FROM telemetry_metric_events
            WHERE occurred_at_utc >= ? AND occurred_at_utc < ? AND workspace_id = 'default'
              AND ((category = 'tool' AND name = 'tool.call')
                OR (category = 'llm' AND name = 'llm.chat_stream' AND status IN ('started','failed'))
                OR (category = 'llm' AND name = 'llm.stream.provider_first_chunk_wait' AND status = 'succeeded'))
            ORDER BY occurred_at_utc
        """, bounds, explain):
            trace = row["trace_id"]
            if row["name"] == "llm.stream.provider_first_chunk_wait":
                if row["duration_ms"] is not None:
                    ttft.append(row["duration_ms"])
                continue
            if row["name"] == "tool.call":
                dims = _parse_json(row["dimensions_json"])
                if isinstance(dims, dict):
                    tool_samples += 1
                    if dims.get("tool_name") == "bootstrap_reboot":
                        reboots += 1
                        in_cohort += trace in traces
                continue
            # EFF-3 can resume in the same command. Both stream events are
            # stamped at request start, so subtract the failed request duration.
            if trace not in controller_traces:
                continue
            when = _parse_datetime(row["occurred_at_utc"])
            if not when:
                continue
            stamp = int(when.timestamp() * 1000)
            if row["status"] == "started":
                if trace in interruptions and stamp >= interruptions[trace]:
                    resumed.append((interruptions.pop(trace), stamp))
            else:
                dims = _parse_json(row["dimensions_json"])
                if (isinstance(dims, dict) and dims.get("cause_category") == "transport"
                        and _boolish(dims.get("cause_retryable"))):
                    interruptions[trace] = stamp + _int_or_zero(row["duration_ms"])
        cards = _merged_cards(conn, start, end, explain)

    recalls, pure = _turn_metrics(_harness_turns(directory, start, end), controller)
    return {
        "start": start.isoformat(), "end": end.isoformat(),
        "recallSamples": len(recalls), "recallP50Ms": _median_number(recalls),
        "recallP95Ms": _percentile(recalls, 95), "recallMaxMs": max(recalls, default=None),
        "heartbeatMs": pure, "parallelPct": _parallel_share(commands, start, end),
        "reboots": reboots if tool_samples else None,
        "rebootsFromWindowCommands": in_cohort if tool_samples else None,
        "ttftP50Ms": _median_number(ttft),
        **_controller_metrics(controller, cards, set(interruptions), resumed),
    }


def print_comparison(data: dict) -> None:
    def duration(ms, unit="s"):
        return "—" if ms is None else f"{ms / (1000 if unit == 's' else 60000):.1f} {unit}"

    def span(values, unit):
        if not values:
            return "—"
        lower, upper = duration(min(values), unit), duration(max(values), unit)
        return (lower if lower == upper else f"{lower}～{upper}") + f" (n={len(values)})"

    def count(value):
        return "—" if value is None else f"{value} 次"

    def gap_duration(ms):
        return duration(ms, "min" if ms is not None and ms >= 60000 else "s")

    recall = (f"{duration(data['recallP50Ms'])} / {duration(data['recallP95Ms'])}"
              f" (n={data['recallSamples']}, max {duration(data['recallMaxMs'])})")
    gap = gap_duration(data["maxGapMs"])
    if data["maxCardGapMs"] is not None:
        gap += f"（开发卡在途 {gap_duration(data['maxCardGapMs'])}）"
    if data["unresolvedFailures"]:
        gap += f"（另有 {data['unresolvedFailures']} 次未观察到恢复）"
    parallel = data["parallelPct"]
    rows = [
        ("memory_recall P50 / P95", "3.3 s / 17～57 s", "≤0.3 s / ≤2.2 s", "≤0.2 s / ≤2.0 s", recall),
        ("纯心跳回合总耗时", "11.7～15.3 s", "≤7 s", "≤5 s", span(data["heartbeatMs"], "s")),
        ("鲸鲸单卡验收合并", "9.8～16.1 min", "≤6 min", "≤1.5 min", span(data["mergeMs"], "min")),
        ("上游瞬时中断后最大断档", "18.1 min", "≤30 s", "≤30 s", gap),
        ("≥2 智能体并行占比", "21.0%", "≥35%", "≥50%", "—" if parallel is None else f"{parallel:.1f}%"),
        ("P1 开发卡建卡至合入关闭", "40～68 min", "25～40 min", "15～25 min", span(data["p1CycleMs"], "min")),
        ("bootstrap_reboot 调用", "6 次/日", "≤4 次/日", "≤2 次/日", count(data["reboots"])),
    ]
    window = " 至 ".join(datetime.fromisoformat(data[k]).strftime("%Y-%m-%d %H:%M") for k in ("start", "end"))
    print(f"**{window}（北京时间，右端不含）**\n")
    print("| 指标 | 基线 12-24 | Wave1 目标 | Wave2+3 目标 | 实测 |")
    print("| --- | ---: | ---: | ---: | ---: |")
    for row in rows:
        print("| " + " | ".join(row) + " |")
    print("\n基线与目标摘自提效方案 §6。并行占比按 11:30～16:27 统计，— 表示无样本。")
    print(f"按本时段创建的命令统计重启为 {count(data['rebootsFromWindowCommands'])}，"
          f"首块等待 P50 为 {duration(data['ttftP50Ms'])}。")


def print_table(rows: list[dict[str, Any]]) -> None:
    if not rows:
        print("(no rows)")
        return
    headers = list(rows[0].keys())
    print("\t".join(headers))
    for row in rows:
        print("\t".join("" if row.get(key) is None else str(row.get(key)) for key in headers))


def main() -> int:
    parser = argparse.ArgumentParser(description="Query Pudding telemetry metrics from SQLite.")
    parser.add_argument("--db", default=str(DEFAULT_DB), help="Path to pudding_platform.db")
    parser.add_argument("--format", choices=("table", "json"), default="table")
    parser.add_argument("--compare", action="store_true", help="Compare BJT day with the 12-24 baseline and Wave targets.")
    parser.add_argument("--day", type=date.fromisoformat, help="BJT day YYYY-MM-DD (default today).")
    parser.add_argument("--since", help="Inclusive BJT start HH:MM (default 00:00).")
    parser.add_argument("--until", help="Exclusive BJT end HH:MM (default 24:00).")
    parser.add_argument("--telemetry-dir", type=Path, help="Directory containing harness-YYYY-MM-DD.jsonl.")
    parser.add_argument("--explain", action="store_true", help="Print comparison query plans to stderr.")
    sub = parser.add_subparsers(dest="command")

    def add_common(p: argparse.ArgumentParser, default_days: int) -> None:
        p.add_argument("--days", type=int, default=default_days, help="Lookback window in days; 0 means all rows.")
        p.add_argument("--session-id", help="Filter by session_id.")

    p_tool = sub.add_parser("tool-usage", help="Summarize tool calls from runtime_activity.")
    add_common(p_tool, 7)

    p_tool_output = sub.add_parser("tool-output", help="List tool output size metrics from telemetry_metric_events.")
    add_common(p_tool_output, 7)
    p_tool_output.add_argument("--min-chars", type=int, default=0, help="Only include rows with at least this many total text chars.")
    p_tool_output.add_argument("--limit", type=int, default=50)

    p_llm = sub.add_parser("llm-latency", help="Summarize LLM gateway latency and token usage.")
    add_common(p_llm, 7)

    p_cache = sub.add_parser("cache-hit-rate", help="Summarize prefix cache hit rates from TokenUsageEvents.")
    add_common(p_cache, 30)

    p_context = sub.add_parser("context-layers", help="Summarize context layer token shares and estimated cache hit rates.")
    add_common(p_context, 30)
    p_context.add_argument("--provider-id", help="Filter by provider_id.")
    p_context.add_argument("--model-id", help="Filter by model_id.")

    p_session = sub.add_parser("session-efficiency", help="Summarize per-session efficiency.")
    add_common(p_session, 7)
    p_session.add_argument("--limit", type=int, default=50)

    p_events = sub.add_parser("event-stats", help="Count session_event_log events by type.")
    add_common(p_events, 7)

    p_telemetry = sub.add_parser("telemetry-summary", help="Summarize telemetry_metric_events by category/name/status.")
    add_common(p_telemetry, 7)

    p_subconscious = sub.add_parser("subconscious-jobs", help="Summarize subconscious job queue metrics.")
    add_common(p_subconscious, 7)

    args = parser.parse_args()
    if args.compare:
        if args.command:
            parser.error("--compare cannot be combined with a subcommand")
        try:
            start, end = _day_window(args.day or datetime.now(BJT).date(), args.since or "00:00", args.until or "24:00")
        except ValueError as exc:
            parser.error(str(exc))
        directory = args.telemetry_dir or Path(args.db).resolve().parent.parent / "telemetry"
        data = compare_metrics(args.db, directory, start, end, explain=args.explain)
        if args.format == "json":
            print(json.dumps(data, ensure_ascii=False, indent=2))
        else:
            print_comparison(data)
        return 0
    if not args.command or any((args.day, args.since, args.until, args.telemetry_dir, args.explain)):
        parser.error("choose --compare [--day YYYY-MM-DD] or a subcommand")
    if args.days < 0:
        parser.error("--days must be nonnegative (0 explicitly selects the entire history)")
    if args.command == "tool-usage":
        rows = query_tool_usage(args.db, days=args.days, session_id=args.session_id)
    elif args.command == "tool-output":
        rows = query_tool_output_stats(
            args.db,
            days=args.days,
            session_id=args.session_id,
            min_chars=args.min_chars,
            limit=args.limit)
    elif args.command == "llm-latency":
        rows = query_llm_latency(args.db, days=args.days, session_id=args.session_id)
    elif args.command == "cache-hit-rate":
        rows = query_cache_hit_rate(args.db, days=args.days, session_id=args.session_id)
    elif args.command == "context-layers":
        rows = query_context_layer_stats(
            args.db,
            days=args.days,
            session_id=args.session_id,
            provider_id=args.provider_id,
            model_id=args.model_id)
    elif args.command == "session-efficiency":
        rows = query_session_efficiency(args.db, days=args.days, session_id=args.session_id, limit=args.limit)
    elif args.command == "event-stats":
        rows = query_event_stats(args.db, days=args.days, session_id=args.session_id)
    elif args.command == "telemetry-summary":
        rows = query_telemetry_summary(args.db, days=args.days, session_id=args.session_id)
    elif args.command == "subconscious-jobs":
        rows = query_subconscious_jobs(args.db, days=args.days, session_id=args.session_id)
    else:
        raise AssertionError(args.command)

    if args.format == "json":
        print(json.dumps(rows, ensure_ascii=False, indent=2))
    else:
        print_table(rows)
    return 0


if __name__ == "__main__":
    try:
        raise SystemExit(main())
    except (OSError, sqlite3.Error) as exc:
        sys.exit(f"只读查询失败，请核对文件路径、权限和表结构。{exc}")
