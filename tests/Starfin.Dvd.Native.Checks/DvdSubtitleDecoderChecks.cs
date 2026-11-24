using System.Diagnostics;
using System.Text.Json;

/// <summary>Explicit local DVD capture regression; copyrighted disc data is never bundled.</summary>
static class DvdSubtitleDecoderChecks
{
    internal static async Task Generated(string? decoder = null)
    {
        decoder ??= Path.Combine(AppContext.BaseDirectory, "decoder", OperatingSystem.IsWindows() ? "ffmpeg.exe" : "ffmpeg");
        string root = Path.Combine(Path.GetTempPath(), "dvd-subtitle-fixture-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        try
        {
            // Authored 2x2 non-forced bitmap, split before the control commands.
            // Repetition exposes stale fragment accumulation when forced-only
            // decoding discards a subtitle without a parser assembling it first.
            byte[] spu = [0, 30, 0, 6, 0x90, 0x90, 0, 0, 0, 6, 1,
                5, 0, 0, 1, 0, 0, 1, 6, 0, 4, 0, 5, 3, 0, 0, 4, 0xff, 0xff, 255];
            string source = Path.Combine(root, "source.vob"), metadata = Path.Combine(root, "source.json");
            using (var output = File.Create(source))
            {
                for (int i = 0; i < 3000; i++)
                {
                    WritePes(output, spu.AsSpan(0, 15));
                    WritePes(output, spu.AsSpan(15));
                }
                using var video = File.OpenRead(Path.Combine(AppContext.BaseDirectory, "Fixtures", "subtitle-black-video.vob"));
                video.CopyTo(output);
            }
            File.WriteAllText(metadata, JsonSerializer.Serialize(new { Subpicture = new DvdSubpicture(0, true,
                "000000,ffffff,000000,000000,000000,000000,000000,000000,000000,000000,000000,000000,000000,000000,000000,000000") }));
            await Run(decoder, source, metadata);
            NativeChecks.Expect(true, "Generated fragmented non-forced subtitles complete under forced-only decoding");
        }
        finally { Directory.Delete(root, true); }
    }

    private static void WritePes(Stream output, ReadOnlySpan<byte> payload)
    {
        int length = payload.Length + 9;
        // Private stream 1, PTS 0, DVD subpicture stream 0.
        output.Write(new byte[] { 0, 0, 1, 0xbd, (byte)(length >> 8), (byte)length, 0x80, 0x80, 5, 0x21, 0, 1, 0, 1, 0x20 });
        output.Write(payload);
    }

    internal static async Task Run(string decoder, string source, string metadata)
    {
        using var document = JsonDocument.Parse(File.ReadAllText(metadata));
        var subtitle = document.RootElement.GetProperty("Subpicture").Deserialize<DvdSubpicture>()
            ?? throw new Exception("Subtitle regression requires a selected DVD subpicture stream.");
        var start = new ProcessStartInfo(Path.GetFullPath(decoder))
        {
            UseShellExecute = false, RedirectStandardOutput = true, RedirectStandardError = true
        };
        // Keep the production forced-only behavior: invisible, non-forced packets
        // still need reassembly. Read all output through EOF, where error-rate
        // failures surface, while discarding the small decoded preview frames.
        string[] arguments = ["-hide_banner", "-loglevel", "warning", "-nostdin",
            "-palette", subtitle.Palette, "-forced_subs_only", "1", "-f", "mpeg", "-i", Path.GetFullPath(source),
            "-filter_complex", $"[0:v:0][0:i:0x{0x20 + subtitle.Stream:x}]overlay=eof_action=pass:repeatlast=0,scale=16:16[frames]",
            "-map", "[frames]", "-an", "-sn", "-c:v", "rawvideo", "-fps_mode", "passthrough", "-f", "rawvideo", "pipe:1"];
        foreach (string argument in arguments) start.ArgumentList.Add(argument);
        using var process = Process.Start(start)!;
        var diagnostics = process.StandardError.ReadToEndAsync();
        long bytes = 0;
        var drain = Task.Run(async () =>
        {
            byte[] buffer = new byte[8192]; int count;
            while ((count = await process.StandardOutput.BaseStream.ReadAsync(buffer)) != 0) bytes += count;
        });
        try
        {
            await Task.WhenAll(process.WaitForExitAsync(), drain).WaitAsync(TimeSpan.FromMinutes(5));
            string errors = await diagnostics;
            if (process.ExitCode != 0 || bytes == 0 || errors.Contains("Error decoding subtitles", StringComparison.Ordinal)
                || errors.Contains("Decode error rate", StringComparison.Ordinal))
                throw new Exception($"DVD subtitle EOF regression: exit={process.ExitCode}, decodedBytes={bytes}\n{errors}");
            Console.WriteLine($"PASS forced-only fragmented DVD subtitles: decoded {bytes} bytes, no subtitle errors, successful EOF.");
        }
        finally
        {
            if (!process.HasExited) { process.Kill(entireProcessTree: true); await process.WaitForExitAsync(); }
            await drain;
            await diagnostics;
        }
    }
}
