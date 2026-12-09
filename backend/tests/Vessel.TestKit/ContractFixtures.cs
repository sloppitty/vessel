using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace Vessel.Tests;

/// <summary>
/// Real API JSON samples shared with the browser guards (<c>frontend/src/test/contracts/*.json</c>). A backend test records
/// them, normalizes what varies per run and fails when the committed file differs; <c>VESSEL_UPDATE_CONTRACT_FIXTURES=1</c>
/// rewrites the file instead. The frontend contract tests parse the same file with the browser guards.
/// </summary>
internal static partial class ContractFixtures
{
    private static readonly JsonSerializerOptions Written = new()
        { WriteIndented = true, Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping };

    /// <summary>
    /// Compares <paramref name="document"/>, normalized, with the committed fixture <paramref name="name"/>, or rewrites it when
    /// <c>VESSEL_UPDATE_CONTRACT_FIXTURES=1</c>. A test that runs on a fixed clock passes <paramref name="fixedClock"/> so its
    /// times stay as recorded: the browser guards check the order and spacing of times, which one fixed instant would hide.
    /// </summary>
    public static async Task AssertMatchesAsync(string name, JsonObject document, bool fixedClock = false)
    {
        var actual = Normalize(document.ToJsonString(Written), fixedClock) + "\n";
        var path = Path(name);
        if (Environment.GetEnvironmentVariable("VESSEL_UPDATE_CONTRACT_FIXTURES") == "1") await File.WriteAllTextAsync(path, actual);
        Assert.Equal(await File.ReadAllTextAsync(path), actual);
    }

    /// <summary>A recorded request: the path the browser builds and the response body it validates.</summary>
    public static JsonObject Exchange(string path, JsonElement body) => new()
    {
        ["path"] = path,
        ["body"] = JsonNode.Parse(body.GetRawText()),
    };

    public static string Path(string name)
    {
        for (var directory = new DirectoryInfo(AppContext.BaseDirectory); directory is not null; directory = directory.Parent)
        {
            var candidate = System.IO.Path.Combine(directory.FullName, "frontend", "src", "test", "contracts");
            if (Directory.Exists(candidate)) return System.IO.Path.Combine(candidate, name);
        }
        throw new DirectoryNotFoundException("frontend/src/test/contracts was not found above the test output.");
    }

    /// <summary>
    /// Replaces GUIDs by first appearance and, unless the recording ran on a fixed clock, timestamps by a fixed instant,
    /// keeping each timestamp's offset form so a serializer change still shows. Sequences, cursor epochs and liveness
    /// are run-dependent too.
    /// </summary>
    public static string Normalize(string json, bool fixedClock = false)
    {
        var ids = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        json = Guid().Replace(json, match =>
        {
            if (!ids.TryGetValue(match.Value, out var stable))
                ids[match.Value] = stable = $"00000000-0000-4000-8000-{ids.Count + 1:D12}";
            return stable;
        });
        if (!fixedClock) json = Timestamp().Replace(json, match => "2026-10-14T03:20:41.1234567" + match.Groups["offset"].Value);
        json = Sequence().Replace(json, match => match.Groups["name"].Value + "\"42\"");
        // Notification feed cursors, {epoch}.{generation}.{position}: only the epoch is random.
        json = NotificationCursor().Replace(json, match => match.Groups["name"].Value + "\"00000000000040008000000000000000." + match.Groups["rest"].Value + "\"");
        // Opaque {epoch}.{sequence} cursors: the stream epoch is random per database.
        json = Cursor().Replace(json, match => match.Groups["name"].Value + "\"00000000000040008000000000000000.42\"");
        return Online().Replace(json, match => match.Groups["name"].Value + "true");
    }

    [GeneratedRegex("[0-9a-f]{8}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{12}", RegexOptions.IgnoreCase)]
    private static partial Regex Guid();
    [GeneratedRegex("""\d{4}-\d{2}-\d{2}T\d{2}:\d{2}:\d{2}(?:\.\d+)?(?<offset>Z|[+-]\d{2}:\d{2})""")]
    private static partial Regex Timestamp();
    [GeneratedRegex("(?<name>\"sequence\":\\s*)\"\\d+\"")]
    private static partial Regex Sequence();
    [GeneratedRegex("(?<name>\"(?:nextCursor|eventPageNextCursor)\":\\s*)\"[0-9a-f]{32}\\.\\d+\"")]
    private static partial Regex Cursor();
    [GeneratedRegex("(?<name>\"(?:nextCursor|cursor)\":\\s*)\"[0-9a-f]{32}\\.(?<rest>\\d+\\.\\d+)\"")]
    private static partial Regex NotificationCursor();
    [GeneratedRegex("""(?<name>"workerOnline":\s*)(?:true|false)""")]
    private static partial Regex Online();
}
