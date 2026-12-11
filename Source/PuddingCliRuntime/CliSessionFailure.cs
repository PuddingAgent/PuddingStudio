namespace PuddingCliRuntime;

public sealed class CliSessionFailure(string reason) : Exception(reason);
