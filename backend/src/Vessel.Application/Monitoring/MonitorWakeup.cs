namespace Vessel.Application.Monitoring;

/// <summary>Lets an accepted Check start the scheduler's next pass early. The default does nothing.</summary>
public interface IMonitorWakeup
{
    void Wake();
}

public sealed class NoMonitorWakeup : IMonitorWakeup
{
    public void Wake() { }
}

/// <summary>
/// Asks the monitor workers for an early scheduler pass once the current unit of work commits; a rollback drops it.
/// The pending request in <c>monitor_accounts</c> is the durable hand-off and its de-duplication: the wake carries
/// nothing, and the scheduler pass rechecks the owner's status before it claims anything. A lost wake costs one tick.
/// </summary>
public interface IMonitorWakeSignal
{
    Task WakeOnCommitAsync(CancellationToken cancellationToken);
}
