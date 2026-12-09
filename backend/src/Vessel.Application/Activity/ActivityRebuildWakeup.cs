namespace Vessel.Application.Activity;

/// <summary>
/// Issue #182: starts the worker's next Activity rebuild sweep early. Hosts that do not rebuild register
/// <see cref="NoActivityRebuildWakeup"/>.
/// </summary>
public interface IActivityRebuildWakeup
{
    void Wake();
}

public sealed class NoActivityRebuildWakeup : IActivityRebuildWakeup
{
    public void Wake() { }
}
