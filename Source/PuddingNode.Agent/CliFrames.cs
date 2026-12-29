using System.Text.Json;
using PuddingNode.Protocol.V1;

namespace PuddingNode.Agent;

internal sealed partial class CliProcess
{
    private static string? Field(JsonElement value, string key) =>
        value.ValueKind == JsonValueKind.Object && value.TryGetProperty(key, out var field) &&
        field.ValueKind == JsonValueKind.String ? field.GetString() : null;

    public async Task TurnAsync(string turnId, JsonElement frame, Emit emit, CancellationToken token)
    {
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(token, _closed.Token);
        var ct = stop.Token;
        var text = Field(frame, "text") ?? throw new InvalidDataException();
        var model = Field(frame, "model");
        if (!codex && model != null)
            await CallAsync("session/set_model", new { sessionId = _thread, modelId = model }, ct);
        var id = ++_id;
        if (codex)
            await WriteAsync(new { jsonrpc = "2.0", id, method = "turn/start", @params = new
                { threadId = _thread, model, input = new[] { new { type = "text", text } } } }, ct);
        else
            await WriteAsync(new { jsonrpc = "2.0", id, method = "session/prompt", @params = new
                { sessionId = _thread, prompt = new[] { new { type = "text", text } } } }, ct);

        void Send(object item, OutputKind kind = OutputKind.CliEvent)
        {
            using var bytes = new MemoryStream();
            JsonSerializer.Serialize(bytes, item);
            bytes.WriteByte((byte)'\n');
            emit(kind, bytes.GetBuffer().AsMemory(0, (int)bytes.Length));
        }
        string? nativeTurn = null;
        var tools = new HashSet<string>();
        var hasText = false;
        while (true)
        {
            var msg = await ReadAsync(ct);
            var method = Field(msg, "method");
            if (method == null)
            {
                if (msg.GetProperty("id").ToString() != id.ToString() || !msg.TryGetProperty("result", out var result))
                    throw new CliProcessException("cli.execution_failed");
                if (!codex)
                {
                    if (Field(result, "stopReason") != "end_turn") throw new CliProcessException("cli.execution_failed");
                    break;
                }
                nativeTurn = result.GetProperty("turn").GetProperty("id").GetString();
                continue;
            }

            if (!msg.TryGetProperty("params", out var p)) continue;
            if (Field(p, codex ? "threadId" : "sessionId") is { } thread && thread != _thread ||
                nativeTurn != null && Field(p, "turnId") is { } turn && turn != nativeTurn)
                throw new CliProcessException("cli.invalid_reply");

            if (msg.TryGetProperty("id", out var rpc))
            {
                if (method is not ("item/commandExecution/requestApproval" or "item/fileChange/requestApproval"
                    or "session/request_permission"))
                    throw new CliProcessException("cli.remote_hub_unsupported");
                var tool = codex ? p : p.GetProperty("toolCall");
                var name = Field(tool, "title") ?? method;
                if (IsHub(name)) throw new CliProcessException("cli.remote_hub_unsupported");
                var callId = "rpc-" + rpc.ToString();
                var command = Field(tool, "command");
                if (tool.TryGetProperty("rawInput", out var raw)) command ??= Field(raw, "CommandLine") ?? Field(raw, "command");
                var category = command != null ? "shell" : method.Contains("fileChange") ? "write" : "other";
                var pending = new Pending(turnId, callId, new(TaskCreationOptions.RunContinuationsAsynchronously));
                _pending = pending;
                Send(new { type = "tool", turnId, callId, name = "studio_native_tool",
                    args = new { category, toolName = name, command, path = Field(tool, "path") } }, OutputKind.ApprovalRequest);
                bool allowed;
                try { allowed = await pending.Answer.Task.WaitAsync(ct); }
                finally { _pending = null; }
                object answer;
                if (codex) answer = new { decision = allowed ? "accept" : "decline" };
                else
                {
                    var choice = p.GetProperty("options").EnumerateArray().FirstOrDefault(o => Field(o, "kind") == "allow_once");
                    object outcome = allowed && Field(choice, "optionId") is { } optionId
                        ? new { outcome = "selected", optionId } : new { outcome = "cancelled" };
                    answer = new { outcome };
                }
                await WriteAsync(new { jsonrpc = "2.0", id = rpc, result = answer }, ct);
                continue;
            }
            if (method == "turn/completed")
            {
                var completed = p.GetProperty("turn");
                if (!codex || nativeTurn == null || Field(completed, "id") != nativeTurn ||
                    Field(completed, "status") != "completed") throw new CliProcessException("cli.execution_failed");
                break;
            }

            string? delta = null;
            bool thinking = false;
            if (method == "session/update")
            {
                var u = p.GetProperty("update");
                var update = Field(u, "sessionUpdate");
                if (update is "agent_message_chunk" or "agent_thought_chunk")
                {
                    thinking = update == "agent_thought_chunk";
                    delta = Field(u.GetProperty("content"), "text");
                }
                if (update is "tool_call" or "tool_call_update")
                    Tool(Field(u, "toolCallId"), Field(u, "title"), Field(u, "status"), update == "tool_call");
            }
            else if (method is "item/agentMessage/delta" or "item/reasoning/summaryTextDelta")
            {
                thinking = method != "item/agentMessage/delta";
                delta = Field(p, "delta");
            }
            else if (method is "item/started" or "item/completed")
            {
                var item = p.GetProperty("item");
                var type = Field(item, "type");
                if (type == "mcpToolCall") throw new CliProcessException("cli.remote_hub_unsupported");
                if (type is "commandExecution" or "fileChange" or "dynamicToolCall")
                    Tool(Field(item, "id"), Field(item, "tool") ?? type, Field(item, "status"), method == "item/started");
                if (type == "agentMessage" && method == "item/completed" && !hasText)
                    delta = Field(item, "text");
            }
            if (!string.IsNullOrEmpty(delta))
            {
                if (!thinking) hasText = true;
                Send(new { type = thinking ? "thinking" : "delta", turnId, delta });
            }
        }
        Send(new { type = "done", turnId });

        void Tool(string? callId, string? name, string? status, bool started)
        {
            if (callId == null) return;
            if (name != null && IsHub(name)) throw new CliProcessException("cli.remote_hub_unsupported");
            if (started && tools.Add(callId))
                Send(new { type = "tool_start", turnId, callId, name = name ?? "tool", arguments = "{}",
                    category = name == "commandExecution" ? "shell" : name == "fileChange" ? "write" : "other" });
            if (status is "completed" or "failed" or "declined" or "cancelled" && tools.Remove(callId))
                Send(new { type = "tool_result", turnId, callId, output = status, exitCode = status == "completed" ? 0 : 1, durationMs = 0 });
        }
    }

    private static bool IsHub(string name) => name.Contains("call_mcp_tool", StringComparison.OrdinalIgnoreCase) ||
        name.Contains("puddinghub", StringComparison.OrdinalIgnoreCase) || name.StartsWith("hub_", StringComparison.OrdinalIgnoreCase);
}
