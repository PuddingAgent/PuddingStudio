namespace PuddingCode.Pipelines;

/// <summary>Carried by durable node requests and restored only while executing the corresponding work.</summary>
public sealed record EventCausationContext(string CorrelationId, string CausationId, int TriggerDepth, string? SourceGraphId)
{
    private static readonly AsyncLocal<EventCausationContext?> Local = new();
    public static EventCausationContext? Current => Local.Value;

    public static IDisposable Push(string correlation, string cause, int depth, string? graph)
    {
        return new EventCausationContext(correlation, cause, depth, graph).Enter();
    }

    public IDisposable Enter()
    {
        var scope = new Scope(Current);
        Local.Value = this;
        return scope;
    }

    private sealed class Scope(EventCausationContext? previous) : IDisposable
    {
        public void Dispose() => Local.Value = previous;
    }
}
