using System.Globalization;

namespace Vessel.Worker;

/// <summary>
/// The file <c>/app/worker-health</c> reads: <c>&lt;unix seconds&gt; &lt;timeout seconds&gt;</c>, so health needs no
/// configuration or journal information. It is written to a temporary file and then moved, so a reader never sees half.
/// </summary>
internal static class HeartbeatFile
{
    public static async Task WriteAsync(string path, DateTimeOffset now, TimeSpan timeout, CancellationToken ct)
    {
        var temporary = path + "." + Guid.NewGuid().ToString("N") + ".new";
        try
        {
            await File.WriteAllTextAsync(temporary, string.Create(CultureInfo.InvariantCulture,
                $"{now.ToUnixTimeSeconds()} {(long)timeout.TotalSeconds}"), ct);
            File.Move(temporary, path, overwrite: true);
        }
        finally { Delete(temporary); }
    }

    /// <summary>Removes a heartbeat so the container turns unhealthy; a missing file or an unwritable directory is ignored.</summary>
    public static void Delete(string path)
    {
        try { File.Delete(path); } catch (Exception error) when (error is IOException or UnauthorizedAccessException) { }
    }
}
