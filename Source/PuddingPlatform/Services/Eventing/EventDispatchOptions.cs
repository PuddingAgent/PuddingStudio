namespace PuddingPlatform.Services.Eventing;

public sealed class EventDispatchOptions
{
    public bool Enabled { get; init; } = true;
    public bool StartFromBeginning { get; init; }
    public int PollIntervalMs { get; init; } = 2000;
    public int MaxTriggerDepth { get; init => field = Math.Clamp(value, 1, 16); } = 4;
}
