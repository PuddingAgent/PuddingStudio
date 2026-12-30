using System.Data;
using System.Data.Common;
using System.Text.Json;
using PuddingCode.Pipelines;
using PuddingPipelineDsl;
using PuddingPipelinePolicy.Contracts;
using PuddingWorkspaceIsolation.Contracts;

namespace PuddingPlatform.Services.Pipelines;

public sealed partial class SqliteTaskPipelineService
{
    private static Task<TaskPipelineRunRecord?> GetRunInternalAsync(DbConnection conn, string runId, CancellationToken ct)
        => new RunReader(conn, runId, ct).ReadAsync();

    private sealed class RunReader(DbConnection conn, string runId, CancellationToken ct)
    {
        public async Task<TaskPipelineRunRecord?> ReadAsync()
        {
            var run = await ReadHeaderAsync();
            if (run is null) return null;

            var messagesByNode = await ReadMessagesAsync();
            var verificationsByNode = await ReadVerificationsAsync();
            var nodes = await ReadNodesAsync(messagesByNode, verificationsByNode);
            run = run with { EdgeDecisions = await ReadCurrentEdgesAsync(conn, null, runId, ct) };

            // Preserve definition node order
            if (run.Definition is not null)
            {
                var order = run.Definition.Nodes.Select((n, idx) => (n.NodeId, idx)).ToDictionary(x => x.NodeId, x => x.idx, StringComparer.Ordinal);
                nodes = nodes.OrderBy(n => order.TryGetValue(n.NodeId, out var i) ? i : int.MaxValue).ToList();
            }

            var revisionsByHandoff = await ReadRevisionsAsync();
            var handoffs = await ReadHandoffsAsync(revisionsByHandoff);
            var events = await ReadEventsAsync();

            var sources = nodes.ToDictionary(n => n.NodeId, StringComparer.Ordinal);
            return run with { Nodes = nodes, Handoffs = handoffs.Select(h =>
                h.Status != "superseded" && sources.TryGetValue(h.FromNodeId, out var source)
                    ? h with { FiredPort = source.FiredPort, OutputJson = source.OutputJson } : h).ToArray(), Events = events };
        }

        private async Task<TaskPipelineRunRecord?> ReadHeaderAsync()
        {
            await using (var cmd = conn.CreateCommand())
            {
                cmd.CommandText = """
                    SELECT run_id, graph_id, revision_id, workspace_id, task_id, root_session_id,
                           title, status, definition_json, input_payload_json, trigger_event_id,
                           created_by, created_at, updated_at, completed_at,
                           default_node_route_key, default_checker_route_key, trigger_depth, correlation_id
                    FROM pipeline_runs WHERE run_id = $rid;
                    """;
                AddParam(cmd, "$rid", runId);
                await using var r = await cmd.ExecuteReaderAsync(ct);
                if (!await r.ReadAsync(ct)) return null;

                var defJson = r.GetString(8);
                var def = ReadStoredGraph(defJson);
                return new TaskPipelineRunRecord
                {
                    RunId = r.GetString(0),
                    GraphId = r.GetString(1),
                    RevisionId = r.GetString(2),
                    WorkspaceId = r.GetString(3),
                    TaskId = r.IsDBNull(4) ? null : r.GetString(4),
                    RootSessionId = r.GetString(5),
                    Title = r.GetString(6),
                    Status = (TaskPipelineRunStatus)r.GetInt32(7),
                    Definition = def,
                    InputPayloadJson = r.IsDBNull(9) ? null : r.GetString(9),
                    TriggerEventId = r.IsDBNull(10) ? null : r.GetString(10),
                    CreatedBy = r.GetString(11),
                    CreatedAtUtc = DateTimeOffset.FromUnixTimeMilliseconds(r.GetInt64(12)),
                    UpdatedAtUtc = DateTimeOffset.FromUnixTimeMilliseconds(r.GetInt64(13)),
                    CompletedAtUtc = r.IsDBNull(14) ? null : DateTimeOffset.FromUnixTimeMilliseconds(r.GetInt64(14)),
                    DefaultNodeRouteKey = r.IsDBNull(15) ? null : r.GetString(15),
                    DefaultCheckerRouteKey = r.IsDBNull(16) ? null : r.GetString(16),
                    TriggerDepth = r.GetInt32(17),
                    CorrelationId = r.IsDBNull(18) ? null : r.GetString(18)
                };
            }
        }

        private async Task<Dictionary<string, List<TaskPipelineNodeMessageRecord>>> ReadMessagesAsync()
        {
            var messagesByNode = new Dictionary<string, List<TaskPipelineNodeMessageRecord>>(StringComparer.Ordinal);
            await using (var cmd = conn.CreateCommand())
            {
                cmd.CommandText = """
                    SELECT message_id, run_id, node_id, role, author_id, content, reasoning, tool_calls_json, created_at
                    FROM pipeline_node_messages WHERE run_id = $rid ORDER BY created_at ASC;
                    """;
                AddParam(cmd, "$rid", runId);
                await using var r = await cmd.ExecuteReaderAsync(ct);
                while (await r.ReadAsync(ct))
                {
                    var nid = r.GetString(2);
                    if (!messagesByNode.TryGetValue(nid, out var list))
                        messagesByNode[nid] = list = [];
                    list.Add(new TaskPipelineNodeMessageRecord
                    {
                        MessageId = r.GetString(0),
                        RunId = r.GetString(1),
                        NodeId = nid,
                        Role = r.GetString(3),
                        AuthorId = r.GetString(4),
                        Content = r.GetString(5),
                        Reasoning = r.IsDBNull(6) ? null : r.GetString(6),
                        ToolCallsJson = r.IsDBNull(7) ? null : r.GetString(7),
                        CreatedAtUtc = DateTimeOffset.FromUnixTimeMilliseconds(r.GetInt64(8))
                    });
                }
            }
            return messagesByNode;
        }

        private async Task<Dictionary<string, List<TaskPipelineVerificationRecord>>> ReadVerificationsAsync()
        {
            var verificationsByNode = new Dictionary<string, List<TaskPipelineVerificationRecord>>(StringComparer.Ordinal);
            await using (var cmd = conn.CreateCommand())
            {
                cmd.CommandText = """
                    SELECT verification_id, run_id, node_id, loop_index, l1_results_json, final_decision,
                           next_node_status, reason_code, summary, feedback_to_subagent, question_for_human,
                           was_downgraded, created_at
                    FROM pipeline_node_verifications WHERE run_id = $rid ORDER BY loop_index ASC, created_at ASC;
                    """;
                AddParam(cmd, "$rid", runId);
                await using var r = await cmd.ExecuteReaderAsync(ct);
                while (await r.ReadAsync(ct))
                {
                    var nid = r.GetString(2);
                    if (!verificationsByNode.TryGetValue(nid, out var list))
                        verificationsByNode[nid] = list = [];
                    var l1 = JsonSerializer.Deserialize<List<PipelineL1CheckResult>>(r.GetString(4), PipelineDslJson.Options) ?? [];
                    list.Add(new TaskPipelineVerificationRecord
                    {
                        VerificationId = r.GetString(0),
                        RunId = r.GetString(1),
                        NodeId = nid,
                        LoopIndex = r.GetInt32(3),
                        L1Results = l1,
                        FinalDecision = (PipelineVerificationDecision)r.GetInt32(5),
                        NextNodeStatus = (PipelineNodeLifecycleStatus)r.GetInt32(6),
                        ReasonCode = r.GetString(7),
                        Summary = r.GetString(8),
                        FeedbackToSubAgent = r.IsDBNull(9) ? null : r.GetString(9),
                        QuestionForHuman = r.IsDBNull(10) ? null : r.GetString(10),
                        WasDowngraded = r.GetInt32(11) != 0,
                        CreatedAtUtc = DateTimeOffset.FromUnixTimeMilliseconds(r.GetInt64(12))
                    });
                }
            }
            return verificationsByNode;
        }

        private async Task<List<TaskPipelineNodeRunRecord>> ReadNodesAsync(
            Dictionary<string, List<TaskPipelineNodeMessageRecord>> messagesByNode,
            Dictionary<string, List<TaskPipelineVerificationRecord>> verificationsByNode)
        {
            var nodes = new List<TaskPipelineNodeRunRecord>();
            await using (var cmd = conn.CreateCommand())
            {
                cmd.CommandText = """
                    SELECT run_id, node_id, title, kind, status, approval_gate_mode, attempt,
                           verification_loop_count, consecutive_no_progress_count, last_evidence_fingerprint,
                           sub_session_id, lease_id, effective_isolation_mode, working_directory_path,
                           git_branch_name, base_commit_sha, head_commit_sha, last_reply, last_question_for_human,
                           last_verification_decision, last_verification_reason, last_verification_summary,
                           next_eligible_at, updated_at, a.fired_port, a.output_json, a.sub_agent_run_id,
                           a.actual_sub_session_id, a.started_at, a.finished_at, git_repository_root, shared_from_lease_id
                    FROM pipeline_node_runs LEFT JOIN pipeline_node_attempts a USING(run_id,node_id,attempt)
                    WHERE run_id = $rid;
                    """;
                AddParam(cmd, "$rid", runId);
                await using var r = await cmd.ExecuteReaderAsync(ct);
                while (await r.ReadAsync(ct))
                {
                    var nid = r.GetString(1);
                    nodes.Add(new TaskPipelineNodeRunRecord
                    {
                        RunId = r.GetString(0),
                        NodeId = nid,
                        Title = r.GetString(2),
                        Kind = r.GetString(3),
                        Status = (PipelineNodeLifecycleStatus)r.GetInt32(4),
                        ApprovalGateMode = (PipelineApprovalGateMode)r.GetInt32(5),
                        Attempt = r.GetInt32(6),
                        VerificationLoopCount = r.GetInt32(7),
                        ConsecutiveNoProgressCount = r.GetInt32(8),
                        LastEvidenceFingerprint = r.IsDBNull(9) ? null : r.GetString(9),
                        SubSessionId = r.IsDBNull(10) ? null : r.GetString(10),
                        GitRepositoryRoot = r.IsDBNull(30) ? null : r.GetString(30),
                        SharedFromLeaseId = r.IsDBNull(31) ? null : r.GetString(31),
                        LeaseId = r.IsDBNull(11) ? null : r.GetString(11),
                        EffectiveIsolationMode = r.IsDBNull(12) ? null : (WorkspaceIsolationMode)r.GetInt32(12),
                        WorkingDirectoryPath = r.IsDBNull(13) ? null : r.GetString(13),
                        GitBranchName = r.IsDBNull(14) ? null : r.GetString(14),
                        BaseCommitSha = r.IsDBNull(15) ? null : r.GetString(15),
                        HeadCommitSha = r.IsDBNull(16) ? null : r.GetString(16),
                        LastReply = r.IsDBNull(17) ? null : r.GetString(17),
                        LastQuestionForHuman = r.IsDBNull(18) ? null : r.GetString(18),
                        LastVerificationDecision = r.IsDBNull(19) ? null : (PipelineVerificationDecision)r.GetInt32(19),
                        LastVerificationReason = r.IsDBNull(20) ? null : r.GetString(20),
                        LastVerificationSummary = r.IsDBNull(21) ? null : r.GetString(21),
                        NextEligibleAtUtc = r.IsDBNull(22) ? null : DateTimeOffset.FromUnixTimeMilliseconds(r.GetInt64(22)),
                        UpdatedAtUtc = DateTimeOffset.FromUnixTimeMilliseconds(r.GetInt64(23)),
                        FiredPort = r.IsDBNull(24) ? null : r.GetString(24),
                        OutputJson = r.IsDBNull(25) ? null : r.GetString(25),
                        ActiveSubAgentRunId = r.IsDBNull(26) ? null : r.GetString(26),
                        ActualSubSessionId = r.IsDBNull(27) ? null : r.GetString(27),
                        StartedAtUtc = r.IsDBNull(28) ? null : DateTimeOffset.FromUnixTimeMilliseconds(r.GetInt64(28)),
                        FinishedAtUtc = r.IsDBNull(29) ? null : DateTimeOffset.FromUnixTimeMilliseconds(r.GetInt64(29)),
                        Messages = messagesByNode.TryGetValue(nid, out var ms) ? ms : Array.Empty<TaskPipelineNodeMessageRecord>(),
                        Verifications = verificationsByNode.TryGetValue(nid, out var vs) ? vs : Array.Empty<TaskPipelineVerificationRecord>()
                    });
                }
            }
            return nodes;
        }

        private async Task<Dictionary<string, List<TaskPipelineHandoffRevisionRecord>>> ReadRevisionsAsync()
        {
            var revisionsByHandoff = new Dictionary<string, List<TaskPipelineHandoffRevisionRecord>>(StringComparer.Ordinal);
            await using (var cmd = conn.CreateCommand())
            {
                cmd.CommandText = """
                    SELECT r.handoff_id, r.version, r.edited_by, r.downstream_context_mode, r.message_markdown, r.comment, r.created_at
                    FROM pipeline_handoff_revisions r
                    INNER JOIN pipeline_handoff_envelopes h ON h.handoff_id = r.handoff_id
                    WHERE h.run_id = $rid ORDER BY r.version ASC;
                    """;
                AddParam(cmd, "$rid", runId);
                await using var r = await cmd.ExecuteReaderAsync(ct);
                while (await r.ReadAsync(ct))
                {
                    var hid = r.GetString(0);
                    if (!revisionsByHandoff.TryGetValue(hid, out var list))
                        revisionsByHandoff[hid] = list = [];
                    list.Add(new TaskPipelineHandoffRevisionRecord
                    {
                        HandoffId = hid,
                        Version = r.GetInt32(1),
                        EditedBy = r.GetString(2),
                        DownstreamContextMode = r.GetString(3),
                        MessageMarkdown = r.GetString(4),
                        Comment = r.IsDBNull(5) ? null : r.GetString(5),
                        CreatedAtUtc = DateTimeOffset.FromUnixTimeMilliseconds(r.GetInt64(6))
                    });
                }
            }
            return revisionsByHandoff;
        }

        private async Task<List<TaskPipelineHandoffRecord>> ReadHandoffsAsync(
            Dictionary<string, List<TaskPipelineHandoffRevisionRecord>> revisionsByHandoff)
        {
            var handoffs = new List<TaskPipelineHandoffRecord>();
            await using (var cmd = conn.CreateCommand())
            {
                cmd.CommandText = """
                    SELECT handoff_id, run_id, from_node_id, to_node_ids_json, version, status,
                           summary_markdown, git_branch_name, base_commit_sha, head_commit_sha,
                           changed_files_json, diff_summary, l1_passed, l2_decision, loop_count,
                           downstream_context_mode, downstream_message_md, edited_by, updated_at
                    FROM pipeline_handoff_envelopes WHERE run_id = $rid ORDER BY updated_at ASC;
                    """;
                AddParam(cmd, "$rid", runId);
                await using var r = await cmd.ExecuteReaderAsync(ct);
                while (await r.ReadAsync(ct))
                {
                    var hid = r.GetString(0);
                    handoffs.Add(new TaskPipelineHandoffRecord
                    {
                        HandoffId = hid,
                        RunId = r.GetString(1),
                        FromNodeId = r.GetString(2),
                        ToNodeIds = JsonSerializer.Deserialize<string[]>(r.GetString(3)) ?? Array.Empty<string>(),
                        Version = r.GetInt32(4),
                        Status = r.GetString(5),
                        SummaryMarkdown = r.GetString(6),
                        GitBranchName = r.IsDBNull(7) ? null : r.GetString(7),
                        BaseCommitSha = r.IsDBNull(8) ? null : r.GetString(8),
                        HeadCommitSha = r.IsDBNull(9) ? null : r.GetString(9),
                        ChangedFiles = JsonSerializer.Deserialize<string[]>(r.GetString(10)) ?? Array.Empty<string>(),
                        DiffSummary = r.GetString(11),
                        L1Passed = r.GetInt32(12) != 0,
                        L2Decision = (PipelineVerificationDecision)r.GetInt32(13),
                        LoopCount = r.GetInt32(14),
                        DownstreamContextMode = r.GetString(15),
                        DownstreamMessageMarkdown = r.GetString(16),
                        EditedBy = r.IsDBNull(17) ? null : r.GetString(17),
                        UpdatedAtUtc = DateTimeOffset.FromUnixTimeMilliseconds(r.GetInt64(18)),
                        Revisions = revisionsByHandoff.TryGetValue(hid, out var revs) ? revs : Array.Empty<TaskPipelineHandoffRevisionRecord>()
                    });
                }
            }
            return handoffs;
        }

        private async Task<List<TaskPipelineEventRecord>> ReadEventsAsync()
        {
            var events = new List<TaskPipelineEventRecord>();
            await using (var cmd = conn.CreateCommand())
            {
                cmd.CommandText = """
                    SELECT event_id, run_id, sequence, event_type, node_id, actor, summary, occurred_at
                    FROM pipeline_events WHERE run_id = $rid ORDER BY sequence ASC LIMIT 200;
                    """;
                AddParam(cmd, "$rid", runId);
                await using var r = await cmd.ExecuteReaderAsync(ct);
                while (await r.ReadAsync(ct))
                {
                    events.Add(new TaskPipelineEventRecord
                    {
                        EventId = r.GetString(0),
                        RunId = r.GetString(1),
                        Sequence = r.GetInt64(2),
                        EventType = r.GetString(3),
                        NodeId = r.IsDBNull(4) ? null : r.GetString(4),
                        Actor = r.GetString(5),
                        Summary = r.GetString(6),
                        OccurredAtUtc = DateTimeOffset.FromUnixTimeMilliseconds(r.GetInt64(7))
                    });
                }
            }
            return events;
        }
    }
}
