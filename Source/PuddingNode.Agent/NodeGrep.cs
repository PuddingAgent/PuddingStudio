using System.Text;
using System.Text.Json;
using PuddingGrep;

namespace PuddingNode.Agent;

internal static class NodeGrep
{
    // Report incomplete coverage as an error, never an empty successful result.
    internal static async Task<byte[]> SearchAsync(Workspace space, string path, string pattern, CancellationToken ct)
    {
        if (pattern.Length is 0 or > 512) throw new InvalidDataException();
        using var budget = CancellationTokenSource.CreateLinkedTokenSource(ct);
        budget.CancelAfter(TimeSpan.FromSeconds(10));
        GrepMatcher matcher;
        try
        {
            matcher = GrepMatcher.ForRegex(pattern, caseSensitive: true,
                TimeSpan.FromMilliseconds(250), nonBacktracking: true);
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException)
        {
            throw new InvalidDataException();
        }

        int remaining = 64 * 1024 * 1024;
        using var output = new MemoryStream();
        using var writer = new Utf8JsonWriter(output);
        writer.WriteStartArray();
        foreach (var (relative, directory) in space.Enumerate(path, true, budget.Token))
        {
            if (directory) continue;
            var data = await space.ReadAsync(relative, budget.Token, remaining);
            remaining -= data.Length;
            using var lines = new StringReader(Encoding.UTF8.GetString(data));
            int number = 0;
            while (lines.ReadLine() is { } line)
            {
                budget.Token.ThrowIfCancellationRequested();
                number++;
                var outcome = matcher.TryMatch(line, budget.Token);
                if (outcome == GrepMatchOutcome.Timeout) throw new OperationCanceledException();
                if (outcome == GrepMatchOutcome.NoMatch) continue;
                writer.WriteStartObject();
                writer.WriteString("path", relative);
                writer.WriteNumber("line", number);
                writer.WriteString("text", line.AsSpan(0, Math.Min(line.Length, 1024)));
                writer.WriteEndObject();
                if (writer.BytesCommitted + writer.BytesPending > Workspace.MaxFile - 1) throw new LimitException();
            }
        }
        budget.Token.ThrowIfCancellationRequested();
        writer.WriteEndArray();
        writer.Flush();
        return output.ToArray();
    }
}
