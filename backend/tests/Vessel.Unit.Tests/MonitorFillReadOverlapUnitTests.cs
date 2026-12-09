using Vessel.Application.Monitoring;

namespace Vessel.Tests;

/// <summary>#184: the incremental fill read's overlap is configurable and stays wider than the adapters' clock allowance.</summary>
public sealed class MonitorFillReadOverlapUnitTests
{
    [Fact]
    public void Fill_read_overlap_defaults_to_ten_minutes_and_is_validated()
    {
        Assert.Equal(TimeSpan.FromMinutes(10), new MonitorOptions().FillReadOverlap);
        new MonitorOptions().Validate();
        new MonitorOptions { FillReadOverlap = TimeSpan.FromDays(30) }.Validate();
        // The adapters accept venue times up to five minutes ahead; a shorter overlap could skip a late fill.
        Assert.Throws<InvalidOperationException>(() => new MonitorOptions { FillReadOverlap = TimeSpan.FromMinutes(5) }.Validate());
        Assert.Throws<InvalidOperationException>(() => new MonitorOptions { FillReadOverlap = TimeSpan.FromDays(31) }.Validate());
    }

    [Fact]
    public void Omission_reread_period_defaults_to_three_days_and_is_validated()
    {
        Assert.Equal(TimeSpan.FromDays(3), new MonitorOptions().OmissionRereadPeriod);
        new MonitorOptions { OmissionRereadPeriod = TimeSpan.FromHours(1) }.Validate();
        new MonitorOptions { OmissionRereadPeriod = TimeSpan.FromDays(30) }.Validate();
        Assert.Throws<InvalidOperationException>(() => new MonitorOptions { OmissionRereadPeriod = TimeSpan.FromMinutes(59) }.Validate());
        Assert.Throws<InvalidOperationException>(() => new MonitorOptions { OmissionRereadPeriod = TimeSpan.FromDays(31) }.Validate());
    }
}
