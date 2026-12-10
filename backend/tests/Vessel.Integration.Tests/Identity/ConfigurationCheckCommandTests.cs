using Microsoft.Extensions.Configuration;
using Vessel.Api;
using Vessel.Application.Ownership;

namespace Vessel.Tests.Identity;

/// <summary><c>check-config</c> must reject everything the API/workers reject at startup, before deploy/migrate applies a bundle.</summary>
public sealed class ConfigurationCheckCommandTests
{
    private const string Secret = "synthetic-token-must-never-echo-0123456789";
    // Unreachable on purpose: the check must never open it.
    private const string Connection = "Host=192.0.2.1;Port=1;Database=none;Username=none;Password=synthetic-password;Timeout=1";

    private static IConfiguration Wallet(Dictionary<string, string?>? overrides = null) => Build(new()
    {
        ["Vessel:Auth:OwnerId"] = "22222222-2222-4222-8222-222222222222",
        ["Vessel:Identity:Origins:0"] = "https://diary.example.com", ["Vessel:Identity:Registration"] = "Closed",
        ["ConnectionStrings:Vessel"] = Connection
    }, overrides);

    private static IConfiguration Build(Dictionary<string, string?> values, Dictionary<string, string?>? overrides) =>
        new ConfigurationBuilder().AddInMemoryCollection(values.Concat(overrides ?? []).GroupBy(x => x.Key)
            .ToDictionary(x => x.Key, x => x.Last().Value)).Build();

    private static (int Code, string Output) Check(IConfiguration configuration, bool development = false)
    {
        var output = new StringWriter();
        return (ConfigurationCheckCommand.Check(configuration, development, output), output.ToString());
    }

    [Fact]
    public void Valid_wallet_configurations_pass_without_a_database()
    {
        var wallet = Check(Wallet());
        Assert.Equal(0, wallet.Code);
        Assert.Contains("valid for wallet sign-in", wallet.Output);
        // An explicit Wallet mode from an earlier opt-in stays valid.
        Assert.Equal(0, Check(Wallet(new() { ["Vessel:Auth:Mode"] = "Wallet" })).Code);
        // Development keeps the API's relaxed rules: plain HTTP origins, the default owner, no database.
        Assert.Equal(0, Check(Wallet(new() { ["Vessel:Identity:Origins:0"] = "http://localhost:5173",
            ["Vessel:Auth:OwnerId"] = null, ["ConnectionStrings:Vessel"] = null }), development: true).Code);
    }

    public static TheoryData<string, string?, string> Invalid => new()
    {
        { "Vessel:Auth:Mode", "Token", "Vessel:Auth:Mode" },
        { "Vessel:Auth:Mode", "wallet", "Vessel:Auth:Mode" },
        { "Vessel:Auth:Mode", "", "Vessel:Auth:Mode" },
        { "Vessel:Auth:Token", Secret, "Vessel:Auth:Token" },
        { "ConnectionStrings:Vessel", null, "ConnectionStrings__Vessel" },
        { "Vessel:Identity:Origins:0", "http://diary.example.com", "Vessel:Identity:Origins" },
        { "Vessel:Identity:Origins:0", null, "Vessel:Identity:Origins" },
        { "Vessel:Identity:Registration", "Clsoed", "Vessel:Identity:Registration" },
        { "Vessel:Identity:AllowList:0", "not-an-address", "Vessel:Identity:AllowList" },
        { "Vessel:Identity:AllowList", "0x1111111111111111111111111111111111111111,not-an-address", "Vessel:Identity:AllowList" },
        { "Vessel:Identity:Session:IdleHours", "48", "Vessel:Identity:Session" },
        { "Vessel:Identity:MaxSessionsPerUser", "0", "Vessel:Identity:MaxSessionsPerUser" },
        { "Vessel:Identity:CookieName", "vessel", "Vessel:Identity:CookieName" },
        { "Vessel:Identity:Schema", "Bad-Schema", "Vessel:Identity:Schema" },
        { "Vessel:Auth:OwnerId", null, "Vessel:Auth:OwnerId" },
        { "Vessel:Auth:OwnerId", "not-a-guid", "Vessel:Auth:OwnerId" },
        { "Vessel:Database:LockTimeout", "ten seconds", "Vessel:Database:LockTimeout" },
        { "Vessel:Database:StatementTimeout", "00:00:05", "Vessel:Database:LockTimeout must not be longer" },
        { "Vessel:Database:StatementTimeout", "00:01:00", "Vessel:Database:StatementTimeout must be shorter" },
    };

    [Theory]
    [MemberData(nameof(Invalid))]
    public void Configurations_the_application_rejects_fail_with_the_setting_name_only(string key, string? value, string named)
    {
        var (code, output) = Check(Wallet(new() { [key] = value }));
        Assert.Equal(1, code);
        Assert.Contains(named, output);
        Assert.DoesNotContain(Secret, output);
        Assert.DoesNotContain("synthetic-password", output);
        Assert.DoesNotContain("diary.example.com", output);
    }

    [Fact]
    public void Legacy_default_owner_needs_the_explicit_flag_and_then_warns()
    {
        var legacy = new Dictionary<string, string?> { ["Vessel:Auth:OwnerId"] = JournalOwner.Default.ToString() };
        Assert.Equal(1, Check(Wallet(legacy)).Code);
        legacy["Vessel:Identity:AllowLegacyDefaultOwner"] = "true";
        var (code, output) = Check(Wallet(legacy));
        Assert.Equal(0, code);
        Assert.Contains("AllowLegacyDefaultOwner", output);
    }

    [Theory]
    [InlineData("AllowList", null)]
    [InlineData("Open", "Open admits any wallet that signs in, with no per-user quotas; use it only on a trusted network")]
    [InlineData("Invitation", null)]
    [InlineData("Closed", null)]
    public void Every_registration_policy_is_valid_and_only_Open_is_warned(string registration, string? warning)
    {
        var (code, output) = Check(Wallet(new() { ["Vessel:Identity:Registration"] = registration }));
        Assert.Equal(0, code);
        if (warning is null) Assert.DoesNotContain("Warning:", output);
        else Assert.Contains(warning, output);
    }

    [Theory]
    [InlineData("")]
    [InlineData("0xAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAA, 0xbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbb,")]
    public void Allow_list_reads_one_comma_separated_value_as_Compose_passes_it(string value)
    {
        var configuration = Wallet(new() { ["Vessel:Identity:Registration"] = "AllowList", ["Vessel:Identity:AllowList"] = value });
        Assert.Equal(0, Check(configuration).Code);
        var settings = Vessel.Identity.IdentitySettings.Read(configuration, development: false);
        string[] expected = value == "" ? [] : ["0xaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa", "0xbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbb"];
        Assert.Equal(expected, settings.AllowList);
    }

    [Fact]
    public void Binder_errors_never_quote_configured_values()
    {
        var (code, output) = Check(Wallet(new() { ["Vessel:Identity:AllowLegacyDefaultOwner"] = "synthetic-not-a-bool" }));
        Assert.Equal(1, code);
        Assert.DoesNotContain("synthetic-not-a-bool", output);
    }

    [Fact]
    public void Positional_arguments_are_a_usage_error()
    {
        var output = new StringWriter();
        Assert.Equal(2, ConfigurationCheckCommand.Run(["unexpected"], output));
        Assert.Contains("check-config", output.ToString());
    }
}
