using System.Globalization;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.Logging;

namespace Starfin.Dvd.Plugin.Import;

public sealed record LogPage(string[] Lines, string? Before, bool HasOlder);

public sealed class OperationLog(ImportPaths paths, ILogger<OperationLog> logger, Func<bool>? diagnosticsEnabled = null)
{
    public bool PlaybackDiagnosticsEnabled => diagnosticsEnabled?.Invoke() ?? Plugin.Instance?.Configuration.EnablePlaybackDiagnostics == true;
    private readonly object _gate = new();
    private long _sequence = DateTime.UtcNow.Ticks;
    private const long Limit = 5 * 1024 * 1024;
    private string Current => Path.Combine(paths.Root, "logs", "log.txt");
    private string Previous => Path.Combine(paths.Root, "logs", "log.1.txt");

    public void Write(string level, string message, Guid? library = null, Guid? disc = null, string? name = null, string? libraryName = null)
    {
        // Disk/log errors must not lose a successfully processed disc. Jellyfin retains diagnostics.
        try
        {
            lock (_gate)
            {
                string Clean(string value) => value.Replace('\r', ' ').Replace('\n', ' ');
                var context = new List<string>();
                if (library.HasValue) context.Add($"library={library}");
                // Quote names so delimiters, quotes and newlines remain data,
                // not field boundaries. Historical entries keep their old format.
                if (!string.IsNullOrWhiteSpace(libraryName)) context.Add($"libraryName={JsonSerializer.Serialize(Clean(libraryName))}");
                if (disc.HasValue) context.Add($"disc={disc}");
                if (!string.IsNullOrWhiteSpace(name)) context.Add($"name={JsonSerializer.Serialize(Clean(name))}");
                string detail = Clean(context.Count > 0
                    ? $"{string.Join(" ", context)} | {message}"
                    : message);
                if (detail.Length > 4096) detail = detail[..4096] + "…";
                _sequence = Math.Max(_sequence + 1, DateTime.UtcNow.Ticks);
                string line = $"{_sequence:D19} | {DateTimeOffset.UtcNow:O} | {level} | {detail}\n";
                Directory.CreateDirectory(Path.GetDirectoryName(Current)!);
                if (File.Exists(Current) && new FileInfo(Current).Length + Encoding.UTF8.GetByteCount(line) > Limit)
                    File.Move(Current, Previous, overwrite: true);
                File.AppendAllText(Current, line, new UTF8Encoding(false));
            }
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        { logger.LogError(e, "Unable to write Starfin DVD operation log"); }
        var severity = level switch
        {
            "ERROR" => LogLevel.Error,
            "WARN" => LogLevel.Warning,
            _ => LogLevel.Information
        };
        logger.Log(severity, "DVD {Level}: {Message} (library {Library}, disc {Disc}, {Name})", level, message, library, disc, name);
    }

    public LogPage Read(string? before, int count = 200)
    {
        if (before is not null && (before.Length != 19 || !long.TryParse(before, NumberStyles.None, CultureInfo.InvariantCulture, out _)))
            throw new ArgumentException("Invalid log cursor.");
        count = Math.Clamp(count, 1, 500);
        lock (_gate)
        {
            var lines = new[] { Previous, Current }.Where(File.Exists).SelectMany(File.ReadLines)
                .Where(x => x.Length >= 19 && (before is null || string.CompareOrdinal(x[..19], before) < 0))
                .TakeLast(count + 1).ToArray();
            bool older = lines.Length > count;
            var page = lines.TakeLast(count).ToArray();
            return new(page.Select(x => x.Length > 22 ? x[22..] : x).ToArray(), page.FirstOrDefault()?[..19], older);
        }
    }

    public void Clear()
    {
        lock (_gate)
        {
            if (File.Exists(Current)) File.Delete(Current);
            if (File.Exists(Previous)) File.Delete(Previous);
        }
    }
}
