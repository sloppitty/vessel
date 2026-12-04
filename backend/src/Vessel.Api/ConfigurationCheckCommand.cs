using Vessel.Identity;

namespace Vessel.Api;

/// <summary>
/// Configuration-only preflight for <c>deploy/migrate</c>: applies the API's startup validation (production settings
/// and identity settings, which the workers read too) without connecting to the database, so a first install with no
/// identity tables can be checked before either migration bundle runs. Messages name settings, never their values.
/// Exit codes: 0 valid, 1 invalid configuration, 2 usage.
/// </summary>
public static class ConfigurationCheckCommand
{
    private const string Usage = """
        Usage: dotnet Vessel.Api.dll check-config [--Vessel:Key=value …]
        Validates the authentication, identity and database session settings exactly as the API and workers do at startup,
        without opening a database connection. Exit codes: 0 valid, 1 invalid, 2 usage.
        """;

    public static int Run(string[] args, TextWriter output)
    {
        if (args is ["--help"]) { output.WriteLine(Usage); return 0; }
        if (args.Any(arg => !arg.StartsWith("--", StringComparison.Ordinal))) { output.WriteLine(Usage); return 2; }
        try
        {
            // The API host's own configuration sources and environment, so nothing here can diverge from startup.
            var builder = WebApplication.CreateBuilder(new WebApplicationOptions { Args = args });
            return Check(builder.Configuration, builder.Environment.IsDevelopment(), output);
        }
        catch (Exception error) when (error is not OperationCanceledException)
        {
            output.WriteLine("The configuration could not be read. Check private configuration.");
            return 1;
        }
    }

    public static int Check(IConfiguration configuration, bool development, TextWriter output)
    {
        try
        {
            // Program.cs order: production settings outside Development, then the identity settings every host resolves.
            if (!development) ProductionConfiguration.Validate(configuration);
            var settings = IdentitySettings.Read(configuration, development);
            // The request and worker session limits (lock and statement timeouts), read as every host reads them.
            Vessel.Persistence.DatabaseLimits.Read(configuration);
            if (settings.LegacyOwnerOverride && settings.OwnerId == Vessel.Application.Ownership.JournalOwner.Default)
                output.WriteLine("Warning: Vessel:Identity:AllowLegacyDefaultOwner permits the legacy default owner.");
            // AllowList stays unsupported until per-user quotas exist (delivery contract §13). Open is supported without
            // them for a trusted network only (owner decision, December 4, 2026), so it is valid but always warned.
            if (settings.Registration == "AllowList")
                output.WriteLine("Warning: Vessel:Identity:Registration=AllowList is unsupported until per-user quotas exist; use Closed, Invitation or Open.");
            if (settings.Registration == "Open")
                output.WriteLine("Warning: Vessel:Identity:Registration=Open admits any wallet that signs in, with no per-user quotas; use it only on a trusted network.");
            output.WriteLine("Configuration is valid for wallet sign-in.");
            return 0;
        }
        catch (Exception error) when (error is InvalidOperationException && error.Source is "Vessel.Api" or "Vessel.Identity" or "Vessel.Persistence")
        {
            output.WriteLine(error.Message);
            return 1;
        }
        catch (Exception error) when (error is not OperationCanceledException)
        {
            // Binder and provider errors can quote configured values; print none of them.
            output.WriteLine("The configuration is invalid. Check private configuration.");
            return 1;
        }
    }
}
