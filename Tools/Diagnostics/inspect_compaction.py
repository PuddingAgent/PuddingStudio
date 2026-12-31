"""Inspect one local compaction and the first model request after it (read only)."""
from __future__ import annotations

import argparse
import json
import sys
from pathlib import Path

from pudding_paths import resolve_data_paths


def records(path: Path):
    with path.open(encoding="utf-8-sig") as src:
        for number, line in enumerate(src, 1):
            try:
                event = json.loads(line)
            except json.JSONDecodeError:
                print(f"无法解析 {path.name} 第 {number} 行，记录可能还在写入。", file=sys.stderr)
                continue
            if event.get("schema") == "pudding.compaction-snapshot/1":
                yield event


def timeline(events):
    previous = None
    summary = None
    for event in events:
        detail = event["detail"]
        if event["kind"] == "outcome" and detail.get("applied"):
            summary = detail.get("summaryMarkdown")
        item = {k: detail[k] for k in (
            "mode", "nextSessionId", "phase", "errorCode", "errorType", "applied",
            "outcome", "reason", "attempts", "beforeTokens", "afterTokens", "reclaimTokens",
            "durationMs", "summaryMessageId", "modelId", "invocationId", "omittedKind", "diagnosticFile"
        ) if k in detail}
        if "messages" in detail:
            item["messageCount"] = len(detail["messages"])
            if event["kind"] == "first_input" and summary:
                item["exactSummaryMessageIndexes"] = [
                    m["index"] for m in detail["messages"] if summary in (m.get("content") or "")
                ]
        if "tools" in detail:
            tools = {t if isinstance(t, str) else t["name"] for t in detail["tools"]}
            item["toolCount"] = len(tools)
            if previous is not None and tools != previous:
                item.update(added=sorted(tools - previous), removed=sorted(previous - tools))
            previous = tools
        yield {"atUtc": event["atUtc"], "kind": event["kind"], **item}


def main():
    parser = argparse.ArgumentParser(description="按整理卡记录 ID 或源会话、后继会话 ID 查询本地快照")
    parser.add_argument("--data-root", help="Pudding 数据根目录")
    parser.add_argument("--id", help="压缩记录 ID，可带界面上的 compaction: 前缀")
    parser.add_argument("--session", help="原会话或新会话 ID")
    parser.add_argument("--part", choices=("list", "timeline", "source", "generated", "summary", "input"))
    args = parser.parse_args()
    root = resolve_data_paths(args.data_root).diagnostics_logs_root / "compaction-snapshots"
    part = args.part or ("timeline" if args.id else "list")
    matches = 0
    for path in sorted(root.glob("*.jsonl"), key=lambda p: p.stat().st_mtime, reverse=True):
        first = next(records(path), None)
        if not first:
            continue
        cid = first["compactionId"]
        if args.id and args.id not in (cid, "compaction:" + cid):
            continue
        events = list(records(path))
        next_id = next((e["detail"]["nextSessionId"] for e in reversed(events)
                        if e["detail"].get("nextSessionId")), None)
        if args.session and args.session not in (first["sessionId"], next_id):
            continue
        matches += 1
        if part == "list":
            print(first["atUtc"], cid, first["sessionId"], "→", next_id or "—", events[-1]["kind"])
            continue
        if part == "timeline":
            print(json.dumps(dict(file=str(path), compactionId=cid, sessionId=first["sessionId"],
                                  nextSessionId=next_id, events=list(timeline(events))), ensure_ascii=False, indent=2))
            return 0
        kind = {"source": "summary_input", "generated": "generated", "summary": "outcome", "input": "first_input"}[part]
        detail = next((e["detail"] for e in reversed(events) if e["kind"] == kind), {})
        value = detail.get("summaryMarkdown") if part == "summary" else detail
        if part == "summary" and not detail.get("applied"):
            value = None
        if not value:
            print(f"记录 {cid} 中没有 {kind} 的可用内容，请查看 timeline。", file=sys.stderr)
            return 2
        print(value if isinstance(value, str) else json.dumps(value, ensure_ascii=False, indent=2))
        return 0
    if not matches:
        print(f"没有匹配的快照。请核对数据目录、记录 ID 和保留期限。目录为 {root}", file=sys.stderr)
        return 1
    return 0


if __name__ == "__main__":
    sys.stdout.reconfigure(encoding="utf-8")
    raise SystemExit(main())
