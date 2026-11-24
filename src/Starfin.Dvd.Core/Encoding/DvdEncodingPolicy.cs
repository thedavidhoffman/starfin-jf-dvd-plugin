using System.Diagnostics;
using System.Globalization;
using System.Text;
using System.Text.Json;

namespace Starfin.Dvd;

public static class DvdEncodingLog
{
    public static bool IsDiagnostic(string message) => message.StartsWith("DVD encoding:", StringComparison.Ordinal)
        || message.StartsWith("DVD FFmpeg command:", StringComparison.Ordinal);

    // JSON preserves the actual argument boundaries, quotes and backslashes; this
    // is diagnostic data, not a shell command. Split below the operation-log limit.
    public static void Command(Action<string>? log, string purpose, ProcessStartInfo start)
    {
        if (log is null) return;
        string json = JsonSerializer.Serialize(new { purpose, executable = start.FileName,
            workingDirectory = string.IsNullOrEmpty(start.WorkingDirectory) ? Environment.CurrentDirectory : start.WorkingDirectory,
            arguments = start.ArgumentList.ToArray() });
        const int size = 1800;
        int parts = (json.Length + size - 1) / size;
        string id = Guid.NewGuid().ToString("N");
        for (int i = 0; i < parts; i++)
            log($"DVD FFmpeg command: id={id} part={i + 1}/{parts} " + json.Substring(i * size, Math.Min(size, json.Length - i * size)));
    }
}

// Serializable settings snapshot: the native helper has no Jellyfin dependency.
public sealed record DvdEncodingPreferences(string Backend = "none", bool Enabled = false,
    string QsvDevice = "", string VaapiDevice = "");

public sealed record DvdEncodingPlan(string Encoder, string[] DeviceArguments, string FilterSuffix, string Reason)
{
    public bool Hardware => Encoder != "libx264";
    public static DvdEncodingPlan Software(string reason = "Hardware encoding disabled in Jellyfin.") => new("libx264", [], "", reason);

    public string[] VideoArguments(bool playback)
    {
        if (!Hardware) return ["-c:v", "libx264", "-preset", "fast", "-crf", playback ? "16" : "22", "-pix_fmt", "yuv420p"];
        // Hardware quality scales are not x264 CRF. Use bounded VBR for DVD H.264.
        var args = new List<string> { "-c:v", Encoder };
        if (Encoder == "h264_nvenc") args.AddRange(["-preset", "p4", "-rc", "vbr", "-forced-idr", "1"]);
        if (Encoder == "h264_qsv") args.AddRange(["-preset", "medium", "-forced_idr", "1"]);
        if (Encoder == "h264_amf") args.AddRange(["-quality", "quality", "-rc", "vbr_peak", "-forced_idr", "1"]);
        args.AddRange(["-b:v", playback ? "8000k" : "6000k"]);
        if (!playback) args.AddRange(["-maxrate", "8000k", "-bufsize", "16000k"]);
        if (Encoder != "h264_vaapi") args.AddRange(["-pix_fmt", "nv12"]);
        return args.ToArray();
    }
}

/// <summary>Encoder-only policy shared by scan and playback. No GPU decoding or filtering.</summary>
public sealed class DvdEncodingPolicy
{
    private readonly SemaphoreSlim gate = new(1, 1);
    private readonly Dictionary<string, (DateTime Until, DvdEncodingPlan Plan)> cache = new();
    public static DvdEncodingPolicy Shared { get; } = new();

    public static DvdEncodingPlan Candidate(DvdEncodingPreferences settings, bool windows, bool linux)
    {
        if (!settings.Enabled || settings.Backend == "none") return DvdEncodingPlan.Software();
        string backend = settings.Backend.ToLowerInvariant();
        if (backend == "nvenc" && (windows || linux)) return new("h264_nvenc", [], ",format=nv12", "Following Jellyfin: NVIDIA NVENC.");
        if (backend == "amf" && windows) return new("h264_amf", [], ",format=nv12", "Following Jellyfin: AMD AMF.");
        if (backend == "qsv" && (windows || linux))
        {
            string device;
            if (windows)
                device = int.TryParse(settings.QsvDevice, NumberStyles.Integer, CultureInfo.InvariantCulture, out int index) && index >= 0
                    ? $"d3d11va=dvd_device:{index}" : "d3d11va=dvd_device:,vendor_id=0x8086";
            else device = "vaapi=dvd_device:" + (string.IsNullOrWhiteSpace(settings.QsvDevice) ? "/dev/dri/renderD128" : settings.QsvDevice);
            return new("h264_qsv", ["-init_hw_device", device, "-init_hw_device", "qsv=dvd_qsv@dvd_device", "-filter_hw_device", "dvd_qsv"],
                ",format=nv12", "Following Jellyfin: Intel Quick Sync.");
        }
        if (backend == "vaapi" && linux)
            return new("h264_vaapi", ["-init_hw_device", "vaapi=dvd_vaapi:" + (string.IsNullOrWhiteSpace(settings.VaapiDevice) ? "/dev/dri/renderD128" : settings.VaapiDevice),
                "-filter_hw_device", "dvd_vaapi"], ",format=nv12,hwupload", "Following Jellyfin: VA-API.");
        return DvdEncodingPlan.Software($"Jellyfin backend '{backend}' is not supported by DVD encoding on this platform.");
    }

    public async Task<DvdEncodingPlan> SelectAsync(string ffmpeg, DvdEncodingPreferences settings, bool playback,
        CancellationToken token, Func<DvdEncodingPlan, CancellationToken, Task<string?>>? probe = null, Action<string>? log = null)
    {
        var candidate = Candidate(settings, OperatingSystem.IsWindows(), OperatingSystem.IsLinux());
        token.ThrowIfCancellationRequested();
        string profile = playback ? "playback" : "scan";
        log?.Invoke("DVD encoding: requested " + JsonSerializer.Serialize(new { profile, ffmpeg, settings.Backend, settings.Enabled, settings.QsvDevice, settings.VaapiDevice }));
        if (!candidate.Hardware)
        {
            log?.Invoke($"DVD encoding: profile={profile} probe skipped; applied={candidate.Encoder}. {candidate.Reason}");
            return candidate;
        }
        var file = new FileInfo(ffmpeg);
        string key = $"{file.FullName}|{file.Length}|{file.LastWriteTimeUtc.Ticks}|{settings}|{playback}";
        await gate.WaitAsync(token).ConfigureAwait(false);
        try
        {
            if (cache.TryGetValue(key, out var hit) && hit.Until > DateTime.UtcNow)
            {
                log?.Invoke($"DVD encoding: profile={profile} cache hit; applied={hit.Plan.Encoder}; expiresUtc={hit.Until:O}. {hit.Plan.Reason}");
                return hit.Plan;
            }
            log?.Invoke($"DVD encoding: profile={profile} cache miss/expired; probing {candidate.Encoder}; timeout=15s.");
            var clock = Stopwatch.StartNew();
            string? error = probe is null ? await ProbeAsync(ffmpeg, candidate, playback, token, log).ConfigureAwait(false)
                : await probe(candidate, token).ConfigureAwait(false);
            var result = error is null ? candidate with { Reason = candidate.Reason + " FFmpeg encoding probe passed." }
                : DvdEncodingPlan.Software($"{candidate.Encoder} unavailable; using libx264: {error}");
            if (cache.Count >= 32) cache.Clear();
            cache[key] = (DateTime.UtcNow.AddMinutes(error is null ? 30 : 5), result);
            log?.Invoke($"DVD encoding: profile={profile} probe {(error is null ? "passed" : "failed")}; elapsedMs={clock.ElapsedMilliseconds}; applied={result.Encoder}. {result.Reason}");
            return result;
        }
        catch (OperationCanceledException)
        {
            log?.Invoke($"DVD encoding: profile={profile} capability check cancelled; no result cached.");
            throw;
        }
        finally { gate.Release(); }
    }

    private static async Task<string?> ProbeAsync(string ffmpeg, DvdEncodingPlan plan, bool playback, CancellationToken token, Action<string>? log)
    {
        // Test actual frame submission, CPU deinterlacing/scale and a CPU overlay,
        // followed by the same upload/encoder used in production. Output is discarded.
        string filter = "[0:v]bwdif=mode=send_frame,scale=720:576[base];[base][1:v]overlay=shortest=1" + plan.FilterSuffix + "[out]";
        string[] args = ["-hide_banner", "-loglevel", "error", "-nostdin", .. plan.DeviceArguments,
            "-f", "lavfi", "-i", "testsrc2=size=720x480:rate=30000/1001:duration=1",
            "-f", "lavfi", "-i", "color=white:size=64x32:rate=30000/1001:duration=1",
            "-filter_complex", filter, "-map", "[out]", "-an", .. plan.VideoArguments(playback),
            .. (playback ? new[] { "-maxrate", "8000k", "-bufsize", "16000k" } : Array.Empty<string>()),
            "-g", "60", "-bf", "0", "-flags", "+cgop", "-force_key_frames", "expr:gte(t,n_forced*2)", "-frames:v", "12", "-f", "null", "-"];
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
        timeout.CancelAfter(TimeSpan.FromSeconds(15));
        var start = new ProcessStartInfo(ffmpeg) { UseShellExecute = false, CreateNoWindow = true, RedirectStandardError = true, RedirectStandardOutput = true };
        foreach (string arg in args) start.ArgumentList.Add(arg);
        DvdEncodingLog.Command(log, playback ? "playback capability probe" : "scan capability probe", start);
        using var process = new Process { StartInfo = start };
        Task<string>? errors = null; Task<string>? output = null;
        try
        {
            if (!process.Start()) return "FFmpeg did not start.";
            errors = DrainAsync(process.StandardError); output = DrainAsync(process.StandardOutput);
            await process.WaitForExitAsync(timeout.Token).ConfigureAwait(false);
            string detail = await errors.ConfigureAwait(false);
            await output.ConfigureAwait(false);
            return process.ExitCode == 0 ? null : $"Probe exit {process.ExitCode}: {detail.Trim()}";
        }
        catch (OperationCanceledException) when (!token.IsCancellationRequested) { return "Encoding probe timed out."; }
        catch (Exception e) when (e is IOException or System.ComponentModel.Win32Exception) { return e.Message; }
        finally
        {
            if (errors is not null)
            {
                if (!process.HasExited) { process.Kill(true); await process.WaitForExitAsync().ConfigureAwait(false); }
                await errors.ConfigureAwait(false); await output!.ConfigureAwait(false);
            }
        }
    }

    private static async Task<string> DrainAsync(StreamReader reader)
    {
        var tail = new StringBuilder(); char[] buffer = new char[2048]; int count;
        while ((count = await reader.ReadAsync(buffer).ConfigureAwait(false)) > 0)
        { tail.Append(buffer, 0, count); if (tail.Length > 4096) tail.Remove(0, tail.Length - 4096); }
        return tail.ToString();
    }
}
