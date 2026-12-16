using System.Security.Cryptography;
using System.Text.Json;
using PuddingComputer.Connection;
using PuddingComputer.UIAutomation;

namespace PuddingComputer.Worker;

/// <summary>Stable references survive sibling insertions. The snapshot token, not a reference, authorizes a call.</summary>
internal static class ControlProjection
{
    private static string Hash(object value) =>
        Convert.ToHexStringLower(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(value)))[..24];

    private static string? Clip(string? text, int limit) => text?.Length > limit ? text[..limit] + "…" : text;

    internal static string Fingerprint(UiaNode n) => Hash(new
    {
        n.RuntimeId, n.ControlType, n.ClassName, n.AutomationId, n.Name, n.Bounds, n.Value, n.State,
        n.Protected, n.HasKeyboardFocus, n.IsEnabled, n.IsOffscreen, n.Patterns
    });

    internal static ObservedControl[] Project(IReadOnlyList<UiaNode> nodes)
    {
        var duplicates = nodes.Where(n => n.RuntimeId != null).GroupBy(n => n.RuntimeId)
            .Where(g => g.Count() > 1).Select(g => g.Key).ToHashSet();
        var refs = new Dictionary<string, string>();
        var result = new List<ObservedControl>();
        foreach (var n in nodes)
        {
            bool stable = !string.IsNullOrWhiteSpace(n.RuntimeId) && !duplicates.Contains(n.RuntimeId);
            var id = stable ? Hash(n.RuntimeId!) : "local-" + n.Ref;
            refs.Add(n.Ref, id);
            var actions = new List<string>();
            if (stable && !n.Protected && n.IsEnabled && !n.IsOffscreen)
            {
                if (n.Patterns.Contains("Value")) actions.Add("set_value");
                if (n.Patterns.Contains("Invoke")) actions.Add("invoke");
                if (n.Patterns.Contains("Toggle")) actions.Add("toggle");
                if (n.Patterns.Contains("SelectionItem")) actions.Add("select");
                if (n.Patterns.Contains("ExpandCollapse")) actions.AddRange(["expand", "collapse"]);
                if (n.Patterns.Contains("Scroll")) actions.AddRange(["scroll_up", "scroll_down"]);
                if (n.Bounds.Width > 0 && n.Bounds.Height > 0) actions.Add("message_click");
                if (n.HasKeyboardFocus && n.ControlType is "Edit" or "Document") actions.Add("message_type");
            }
            var row = new ControlRow(id, n.ParentRef is null ? null : refs[n.ParentRef],
                Clip(n.ControlType, 64)!, n.Protected ? "[protected]" : Clip(n.Name, 160)!,
                n.Protected ? null : Clip(n.Value, 256), n.Protected ? null : n.State, n.HasKeyboardFocus, actions.ToArray());
            result.Add(new(row, stable ? n.RuntimeId : null, Fingerprint(n)));
        }
        return result.ToArray();
    }
}
