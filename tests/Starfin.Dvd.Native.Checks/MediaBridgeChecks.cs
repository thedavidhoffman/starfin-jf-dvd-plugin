using System.Buffers.Binary;
using System.Diagnostics;
using System.Globalization;

static class MediaBridgeChecks
{
    internal static async Task Protocol()
    {
        await CheckPackets("video-only completion", false, true, Packet(1, [10, 20, 30, 255]), Packet(3));
        await CheckPackets("audio finishes first", true, true, Packet(2, [1, 2, 3, 4]), Packet(4), Packet(1, [10, 20, 30, 255]), Packet(3));
        await CheckPackets("video finishes first", true, true, Packet(1, [10, 20, 30, 255]), Packet(3), Packet(2, [1, 2, 3, 4]), Packet(4));
        await CheckPackets("missing track EOF", false, false, Packet(1, [10, 20, 30, 255]));
        await CheckPackets("truncated frame payload", false, false, Packet(1, [10, 20, 30, 255])[..^1]);
        await CheckPackets("partial PCM sample", true, false, Packet(2, [1, 2, 3]));
        await CheckPackets("audio on video-only stream", false, false, Packet(2, [1, 2, 3, 4]));
        await CheckPackets("duplicate track EOF", true, false, Packet(3), Packet(3));
        await CheckPackets("frame after track EOF", true, false, Packet(3), Packet(1, [10, 20, 30, 255]));
        await CheckPackets("trailing data", false, false, Packet(3), Packet(1, [10, 20, 30, 255]));
        Console.WriteLine("PASS native media bridge completion and invalid-input protocol checks");
    }

    internal static async Task UnequalTracks(string ffmpeg, string root)
    {
        Directory.CreateDirectory(root);
        await RoundTrip(ffmpeg, root);
        // The old two-input encoder deadlocked when either output ended substantially earlier.
        foreach (var (name, videoSeconds, audioSeconds) in new[] { ("video-longer", 6, 2), ("audio-longer", 2, 6), ("long-video-tail", 30, 2) })
        {
            string directory = Path.Combine(root, name); Directory.CreateDirectory(directory);
            string source = Path.Combine(directory, "source.vob");
            await MediaProcessFixture.Ffmpeg(ffmpeg, ["-y", "-f", "lavfi", "-t", videoSeconds.ToString(CultureInfo.InvariantCulture), "-i", "testsrc2=size=320x240:rate=30000/1001",
                "-f", "lavfi", "-t", audioSeconds.ToString(CultureInfo.InvariantCulture), "-i", "sine=frequency=440:sample_rate=48000",
                "-c:v", "mpeg2video", "-c:a", "ac3", "-f", "vob", source]);
            using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(90));
            int[] ids;
            long frames;
            var playback = Guid.NewGuid();
            var measurements = new PlaybackMeasurements<string>(playback, directory);
            measurements.Add(0, "origin");
            using var telemetry = measurements.BeginAttempt();
            using (var pipeline = new DvdPlaybackPipeline(ffmpeg, directory, 0, 0, null, Starfin.Dvd.DvdEncodingPlan.Software(), 320, deadline.Token,
                paceInput: false, filterId: "grain", height: 240, telemetry: telemetry))
            {
                ids = pipeline.ProcessIds;
                using var input = File.OpenRead(source);
                await input.CopyToAsync(pipeline.Input.StandardInput.BaseStream, deadline.Token);
                await pipeline.CompleteAsync(deadline.Token);
                frames = pipeline.RenderedFrames;
                await telemetry.CompleteAsync(deadline.Token);
                measurements.CompleteAttempt();
                NativeChecks.Expect(measurements.Select(playback, 0.1) == "origin", name + " preserves complete production decoder checkpoint associations: " + measurements.Reason);
            }
            NativeChecks.Expect(ids.All(MediaProcessFixture.Exited), name + " releases all pipeline workers");
            NativeChecks.Expect(Math.Abs(frames - videoSeconds * 30000d / 1001) <= 2, name + " preserves video length");
            string playlist = Path.Combine(directory, "index.m3u8");
            NativeChecks.Expect(File.ReadAllText(playlist).Contains("#EXT-X-ENDLIST"), name + " finalizes HLS");
            string decoded = Path.Combine(directory, "frames.gray");
            string audio = Path.Combine(directory, "audio.pcm");
            await MediaProcessFixture.Ffmpeg(ffmpeg, ["-y", "-i", playlist, "-map", "0:v:0", "-vf", "scale=1:1", "-pix_fmt", "gray", "-fps_mode", "passthrough", "-f", "rawvideo", decoded,
                "-map", "0:a:0", "-ac", "2", "-ar", "48000", "-f", "s16le", audio]);
            NativeChecks.Expect(new FileInfo(decoded).Length == frames, name + " encoded stream preserves every rendered frame");
            double audioDuration = new FileInfo(audio).Length / (48000d * 4);
            NativeChecks.Expect(Math.Abs(audioDuration - audioSeconds) < 0.12, name + " preserves audio length without extending it to video length");
        }
        Console.WriteLine("PASS unequal-track filtered playback and complete HLS decoding");
    }

    private static async Task RoundTrip(string ffmpeg, string root)
    {
        byte[] video = Enumerable.Range(0, 120).Select(i => (byte)(i * 17)).ToArray();
        byte[] audio = Enumerable.Range(0, 4000).Select(i => (byte)(i * 31)).ToArray();
        var packets = Enumerable.Range(0, 30).Select(i => Packet(1, video.AsSpan(i * 4, 4).ToArray())).ToList();
        packets.Insert(1, Packet(2, audio)); packets.Insert(2, Packet(4)); packets.Add(Packet(3));
        byte[] nut = await CheckPackets("RGBA/PCM round trip", true, true, packets.ToArray());
        string input = Path.Combine(root, "roundtrip.nut"), pixels = Path.Combine(root, "roundtrip.rgba"), samples = Path.Combine(root, "roundtrip.pcm");
        await File.WriteAllBytesAsync(input, nut);
        await MediaProcessFixture.Ffmpeg(ffmpeg, ["-y", "-i", input, "-map", "0:v:0", "-pix_fmt", "rgba", "-fps_mode", "passthrough", "-f", "rawvideo", pixels,
            "-map", "0:a:0", "-c:a", "pcm_s16le", "-f", "s16le", samples]);
        NativeChecks.Expect(File.ReadAllBytes(pixels).SequenceEqual(video), "Bridge preserves every RGBA byte, including alpha and channel order");
        NativeChecks.Expect(File.ReadAllBytes(samples).SequenceEqual(audio), "Bridge preserves every stereo PCM sample");
    }

    private static byte[] Packet(byte kind, byte[]? payload = null)
    {
        payload ??= [];
        byte[] packet = new byte[8 + payload.Length]; packet[0] = kind;
        BinaryPrimitives.WriteInt32LittleEndian(packet.AsSpan(4), payload.Length);
        payload.CopyTo(packet, 8); return packet;
    }

    private static async Task<byte[]> CheckPackets(string scenario, bool audio, bool success, params byte[][] packets)
    {
        string executable = Path.Combine(AppContext.BaseDirectory, "decoder", OperatingSystem.IsWindows() ? "dvd-media-bridge.exe" : "dvd-media-bridge");
        var start = new ProcessStartInfo(executable) { UseShellExecute = false, CreateNoWindow = true,
            RedirectStandardInput = true, RedirectStandardOutput = true, RedirectStandardError = true };
        foreach (string arg in new[] { "1", "1", audio ? "1" : "0" }) start.ArgumentList.Add(arg);
        using var process = Process.Start(start)!;
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var errors = process.StandardError.ReadToEndAsync(timeout.Token);
        using var output = new MemoryStream();
        var drain = process.StandardOutput.BaseStream.CopyToAsync(output, timeout.Token);
        try
        {
            foreach (byte[] packet in packets) await process.StandardInput.BaseStream.WriteAsync(packet, timeout.Token);
            process.StandardInput.Close();
            await Task.WhenAll(process.WaitForExitAsync(timeout.Token), drain);
            NativeChecks.Expect((process.ExitCode == 0) == success, scenario + ": " + await errors);
            return output.ToArray();
        }
        finally { if (!process.HasExited) { process.Kill(true); await process.WaitForExitAsync(); } }
    }
}
