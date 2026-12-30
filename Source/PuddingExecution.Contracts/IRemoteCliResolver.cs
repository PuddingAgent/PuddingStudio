namespace PuddingExecution.Contracts;

/// <summary>Only an unbound turn may run locally. A failed selection must propagate to the caller.</summary>
public interface IRemoteCliResolver
{
    ICliSessionPort? ResolveCli(string workspace, string agent, string? task);
}
