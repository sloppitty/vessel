using System.Net;
using System.Text.Json.Nodes;
using Vessel.Application.Venues;
using Vessel.Infrastructure.Venues.Lighter;

namespace Vessel.Tests;

/// <summary>
/// Review F1 and F3: a refused public read never refuses the token, and an omitted row seen on two pages counts once.
/// </summary>
public sealed partial class LighterAdapterTests
{
    [Theory]
    [InlineData(HttpStatusCode.Unauthorized)]
    [InlineData(HttpStatusCode.Forbidden)]
    public async Task Refused_public_binding_read_fails_the_read_without_marking_the_token(HttpStatusCode status)
    {
        // Binding the token reads public discovery; its refusal says nothing about the token.
        var handler = new Handler { Reply = request => request.RequestUri!.AbsolutePath.EndsWith("/accountsByL1Address", StringComparison.Ordinal)
            ? Response("""{"code":401,"message":"refused"}""", status) : null };
        var credentials = new Credentials(Token);
        var error = await Assert.ThrowsAnyAsync<VenueReadException>(() => Reader(handler, credentials).ReadAsync(Account(), default));
        Assert.True(VenueFailures.IsReadFailure(error, default));
        Assert.Empty(credentials.Refused);
        Assert.Null(handler.Requests.Single(r => r.Url.Contains("/accountsByL1Address")).Token);
    }

    [Fact]
    public async Task Refused_public_binding_read_in_a_funding_read_does_not_mark_the_token()
    {
        var handler = new Handler { Reply = request => request.RequestUri!.AbsolutePath.EndsWith("/accountsByL1Address", StringComparison.Ordinal)
            ? Response("""{"code":200}""", HttpStatusCode.Forbidden) : null };
        var credentials = new Credentials(Token);
        var result = await Reader(handler, credentials).ReadFundingAsync(Account(), Now.AddDays(-1), Now, default);
        Assert.False(result.Complete);
        Assert.Empty(credentials.Refused);
    }

    [Theory]
    [InlineData(HttpStatusCode.Unauthorized, """{"message":"refused"}""")]
    [InlineData(HttpStatusCode.Forbidden, """{"message":"refused"}""")]
    [InlineData(HttpStatusCode.BadRequest, """{"code":20013,"message":"invalid auth"}""")]
    public async Task Refused_public_catalogue_and_candle_reads_are_read_failures(HttpStatusCode status, string body)
    {
        var handler = new Handler { Reply = request => request.RequestUri!.AbsolutePath.EndsWith("/orderBookDetails", StringComparison.Ordinal)
            ? Response(body, status) : null };
        var error = await Assert.ThrowsAnyAsync<VenueReadException>(() =>
            Reader(handler).ReadCandlesAsync("BTC", "1h", 0, Now.ToUnixTimeMilliseconds(), default));
        Assert.True(VenueFailures.IsReadFailure(error, default));
        Assert.Equal("Lighter refused the public read.", error.Message);
    }

    [Fact]
    public async Task Refused_authenticated_read_still_marks_the_token()
    {
        var handler = new Handler { Reply = request => request.RequestUri!.AbsolutePath.EndsWith("/accountLimits", StringComparison.Ordinal)
            ? Response("""{"message":"refused"}""", HttpStatusCode.Forbidden) : null };
        var credentials = new Credentials(Token);
        var account = Account();
        var result = await Reader(handler, credentials).ReadAsync(account, default);
        Assert.Equal([account.Id], credentials.Refused);
        Assert.Contains(LighterReader.CredentialRefusedNotice, result.HistoryNotice);
    }

    [Fact]
    public async Task An_omitted_row_on_two_pages_counts_once_and_does_not_gap_every_contract()
    {
        var fee = Change(Trade, "maker_fee", JsonValue.Create(100));
        using var handler = CoverageHandler();
        var snapshotReply = handler.Reply!;
        var pages = 0;
        handler.Reply = request => request.RequestUri!.AbsolutePath.EndsWith("/trades", StringComparison.Ordinal)
            ? Response(Change(Trades(Trade + "," + fee), "next_cursor", JsonValue.Create(++pages < 2 ? "page-" + pages : "")))
            : snapshotReply(request);
        var result = await Reader(handler).ReadAsync(Source, default);
        Assert.Equal(2, pages);
        Assert.Equal(1, result.OmittedExecutions);
        var marker = Assert.Single(result.Omissions);
        // The monitor scopes omissions to their contracts only when the markers account for every counted omission.
        Assert.True(result.Omissions.Count >= result.OmittedExecutions);
        Assert.Equal("BTC", marker.ContractId);
        Assert.Contains("Omitted executions: 1 fee-bearing or unverified-fee.", result.HistoryNotice);
    }
}
