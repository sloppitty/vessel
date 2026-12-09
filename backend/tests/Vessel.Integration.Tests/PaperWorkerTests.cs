using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Hosting;
using Vessel.Application.MarketData;
using Vessel.Application.Paper;
using Vessel.Messaging;
using Vessel.Worker;

namespace Vessel.Tests;

public sealed class PaperWorkerTests
{
    [Fact]
    public void Paper_is_explicit_standalone_and_has_no_broker_or_transport_host()
    {
        var builder = Host.CreateApplicationBuilder(new HostApplicationBuilderSettings { DisableDefaults = true });
        builder.Configuration.AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["Vessel:Worker:Modules:0"] = "paper",
            ["Vessel:Auth:OwnerId"] = Guid.NewGuid().ToString(),
            ["Vessel:Identity:Origins:0"] = TestAuthentication.Origin
        });
        WorkerHost.Configure(builder);
        Assert.Contains(builder.Services, x => x.ServiceType == typeof(IPaperTradingService));
        Assert.Contains(builder.Services, x => x.ServiceType == typeof(IHostedService) && x.ImplementationType == typeof(PaperScheduler));
        Assert.DoesNotContain(builder.Services, x => x.ServiceType == typeof(MessagingHost));
        Assert.DoesNotContain(builder.Services, x => x.ImplementationType == typeof(PostgresNotificationListener));
        Assert.Equal("/tmp/vessel-paper-heartbeat", PaperWorkerOptions.From(builder.Configuration).HeartbeatFile);
    }

    [Theory]
    [InlineData("monitor")]
    [InlineData("notifications")]
    [InlineData("unknown")]
    public void Paper_cannot_silently_mix_with_an_existing_or_unknown_module(string other)
    {
        var builder = Host.CreateApplicationBuilder(new HostApplicationBuilderSettings { DisableDefaults = true });
        builder.Configuration.AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["Vessel:Worker:Modules:0"] = "paper", ["Vessel:Worker:Modules:1"] = other
        });
        Assert.Throws<InvalidOperationException>(() => WorkerHost.Configure(builder));
    }

    [Theory]
    [InlineData(0, 1440, 200)]
    [InlineData(30, 5000, 200)]
    [InlineData(30, 1440, 0)]
    public void Paper_worker_public_reads_and_scheduling_are_bounded(int tick, int candles, int plays) =>
        Assert.Throws<InvalidOperationException>(() => new PaperWorkerOptions
        { SchedulerTickSeconds = tick, MaxCandlesPerRead = candles, MaxPlaysPerTick = plays }.Validate());

    [Fact]
    public void Minute_close_is_canonical_and_nonminute_source_intervals_are_not_reinterpreted()
    {
        var at = DateTimeOffset.Parse("2026-10-20T12:00:00Z");
        var raw = new VenueCandle(at.ToUnixTimeMilliseconds(), at.AddMinutes(1).ToUnixTimeMilliseconds() - 1,
            "100", "101", "99", "100", "1", 1);
        var parsed = PaperScheduler.ParseCandle(raw);
        Assert.Equal(at.AddMinutes(1), parsed.CloseAtUtc);
        Assert.Throws<FormatException>(() => PaperScheduler.ParseCandle(raw with { CloseTime = at.AddHours(1).ToUnixTimeMilliseconds() - 1 }));
    }

    [Theory]
    [InlineData(null)]
    [InlineData(-1)]
    public void Paper_source_cannot_invent_whether_an_unknown_trade_count_was_empty(int? trades)
    {
        var at = DateTimeOffset.Parse("2026-10-20T16:17:00Z");
        var raw = new VenueCandle(at.ToUnixTimeMilliseconds(), at.AddMinutes(1).ToUnixTimeMilliseconds() - 1,
            "0.03224", "0.03224", "0.03224", "0.03224", "0", trades);
        Assert.Throws<FormatException>(() => PaperScheduler.ParseCandle(raw));
    }

    [Fact]
    public void Contradictory_empty_candle_is_not_a_proven_no_trade_minute()
    {
        var at = DateTimeOffset.Parse("2026-10-20T16:17:00Z");
        var raw = new VenueCandle(at.ToUnixTimeMilliseconds(), at.AddMinutes(1).ToUnixTimeMilliseconds() - 1,
            "0.03224", "0.03225", "0.03224", "0.03224", "0", 0);
        Assert.Throws<FormatException>(() => PaperScheduler.ParseCandle(raw));
        Assert.Throws<FormatException>(() => PaperScheduler.ParseCandle(raw with { High = raw.Open, Volume = "1" }));
    }

    [Fact]
    public void Recorded_native_empty_minute_preserves_zero_trade_count_instead_of_fabricating_a_touch()
    {
        // Native TNSR sample, 2026-10-20 16:17 UTC; see paper-candle-coverage-research.md.
        var raw = new VenueCandle(1792513020000, 1792513079999,
            "0.03224", "0.03224", "0.03224", "0.03224", "0.0", 0);
        var parsed = PaperScheduler.ParseCandle(raw);
        Assert.Equal(0, parsed.Trades);
        Assert.Equal(0.03224m, parsed.Close);
        Assert.Equal(DateTimeOffset.Parse("2026-10-20T16:18:00Z"), parsed.CloseAtUtc);
    }

    [Theory]
    [InlineData("101.00000000000000000000000000001")]
    [InlineData("79228162514264337593543950336")]
    [InlineData("-1")]
    [InlineData("1e2")]
    [InlineData(".5")]
    [InlineData(" 100")]
    public void A_candle_value_that_is_not_exact_venue_decimal_text_is_rejected_not_rounded(string text)
    {
        var at = DateTimeOffset.Parse("2026-10-20T12:00:00Z");
        var raw = new VenueCandle(at.ToUnixTimeMilliseconds(), at.AddMinutes(1).ToUnixTimeMilliseconds() - 1,
            "100", "101", "99", "100", "1", 1);
        Assert.Throws<FormatException>(() => PaperScheduler.ParseCandle(raw with { High = text }));
        Assert.Throws<FormatException>(() => PaperScheduler.ParseCandle(raw with { Low = text }));
    }

    [Fact]
    public void Exact_candle_text_keeps_every_digit()
    {
        var at = DateTimeOffset.Parse("2026-10-20T12:00:00Z");
        var raw = new VenueCandle(at.ToUnixTimeMilliseconds(), at.AddMinutes(1).ToUnixTimeMilliseconds() - 1,
            "0.0000000000000000000000000001", "79228162514264337593543950335", "0.0000000000000000000000000001",
            "1.2345678901234567890123456789", "1", 1);
        var parsed = PaperScheduler.ParseCandle(raw);
        Assert.Equal(0.0000000000000000000000000001m, parsed.Open);
        Assert.Equal(decimal.MaxValue, parsed.High);
        Assert.Equal(1.2345678901234567890123456789m, parsed.Close);
    }
}
