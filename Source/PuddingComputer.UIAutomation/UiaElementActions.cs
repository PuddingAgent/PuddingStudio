using FlaUI.Core.Definitions;
using Pudding.Contracts.Computer;

namespace PuddingComputer.UIAutomation;

public sealed partial class UiaValueWriter
{
    /// <summary>Only the freshly resolved control may execute. No action falls back to another pattern.</summary>
    public ComputerCompletion Apply(nint window, string runtimeId, string action, string? text,
        Func<UiaNode, bool> admit)
    {
        var resolved = ResolveId(window, runtimeId);
        if (resolved.Element is not { } element) return ComputerCompletion.Blocked;
        var current = FlaUiInspector.Normalize(element, "", null);
        if (!current.IsActionable || current.RuntimeId != runtimeId) return ComputerCompletion.Blocked;
        var patterns = element.Patterns;
        Action? dispatch = action switch
        {
            "invoke" when patterns.Invoke.IsSupported => patterns.Invoke.Pattern.Invoke,
            "toggle" when patterns.Toggle.IsSupported => patterns.Toggle.Pattern.Toggle,
            "select" when patterns.SelectionItem.IsSupported => patterns.SelectionItem.Pattern.Select,
            "expand" when patterns.ExpandCollapse.IsSupported => patterns.ExpandCollapse.Pattern.Expand,
            "collapse" when patterns.ExpandCollapse.IsSupported => patterns.ExpandCollapse.Pattern.Collapse,
            "scroll_up" or "scroll_down" when patterns.Scroll.IsSupported =>
                () => patterns.Scroll.Pattern.Scroll(ScrollAmount.NoAmount,
                    action == "scroll_up" ? ScrollAmount.SmallDecrement : ScrollAmount.SmallIncrement),
            "set_value" when text is not null && patterns.Value.IsSupported && !patterns.Value.Pattern.IsReadOnly.Value =>
                () => patterns.Value.Pattern.SetValue(text),
            _ => null
        };
        if (dispatch is null || !admit(current)) return ComputerCompletion.Blocked;
        try
        {
            dispatch();
            if (action != "set_value") return ComputerCompletion.Dispatched;
            var next = ResolveId(window, runtimeId).Element;
            if (next is null || next.Properties.IsPassword.Value || !next.Patterns.Value.IsSupported)
                return ComputerCompletion.Dispatched;
            return next.Patterns.Value.Pattern.Value.Value == text
                ? ComputerCompletion.Verified : ComputerCompletion.Failed;
        }
        catch { return ComputerCompletion.Unknown; }
    }

    public UiaNode? InspectCurrent(nint window, string runtimeId)
    {
        var element = ResolveId(window, runtimeId).Element;
        return element is null ? null : FlaUiInspector.Normalize(element, "", null);
    }

    private ResolveResult ResolveId(nint window, string runtimeId)
        => window == 0 || string.IsNullOrWhiteSpace(runtimeId)
            ? new ResolveResult(ResolveStatus.NotFound, null, "缺少窗口或控件标识")
            : Resolve(window, new ElementSelector(), runtimeId);
}
