using System.Buffers.Binary;
using System.Diagnostics;
using Starfin.Dvd;

static class EncodingChecks
{
    // Synthetic DVD bitmap packets over generated blue video: no copyrighted
    // fixtures, ISO, Jellyfin instance, credentials, or device are required.
    public static async Task Run(string ffmpeg, string root)
    {
        Directory.CreateDirectory(root);
        string source = Path.Combine(root, "source.mpg");
        await RunFfmpeg(ffmpeg, ["-y", "-f", "lavfi", "-i", "color=c=blue:s=720x480:r=30000/1001",
            "-f", "lavfi", "-i", "sine=frequency=440:sample_rate=48000", "-t", "10",
            "-c:v", "mpeg2video", "-b:v", "2000k", "-c:a", "ac3", "-b:a", "192k", "-f", "vob", source]);
        byte[] media = File.ReadAllBytes(source);
        uint start = VideoTimestamp(media);
        byte[] nav = new byte[23]; nav[2] = 1; nav[3] = 0xbf; nav[5] = 17;
        BinaryPrimitives.WriteUInt32BigEndian(nav.AsSpan(19), start);
        string palette = string.Join(',', Enumerable.Repeat("ffffff", 16));
        var baseline = new DvdSubpicture(0, false, palette);
        var results = new Dictionary<string, double[]>();
        DvdEncodingPlan? availableHardware = null;
        foreach (string backend in new[] { "qsv", "nvenc", "amf" })
        {
            var plan = await DvdEncodingPolicy.Shared.SelectAsync(ffmpeg, new(backend, true), true, default);
            Console.WriteLine("Hardware probe: " + plan.Reason);
            if (plan.Hardware) availableHardware ??= plan;
        }
        var scenarios = new List<string> { "enabled", "forced-only", "absent", "late", "palette-red", "hardware-fallback" };
        if (availableHardware is not null) scenarios.Add("hardware");
        foreach (string scenario in scenarios)
        {
            string dir = Path.Combine(root, scenario); Directory.CreateDirectory(dir);
            var settings = baseline with { ForcedOnly = scenario == "forced-only" };
            if (scenario == "palette-red") settings = settings with { Palette = string.Join(',', Enumerable.Repeat("ff0000", 16)) };
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
            var encoding = scenario == "hardware-fallback" ? new DvdEncodingPlan("invalid_hardware_encoder", [], "", "Injected startup failure")
                : scenario == "hardware" ? availableHardware : null;
            using (var output = new DvdTranscoder(ffmpeg, dir, 0, 0, timeout.Token, settings, encoding, useSlang: false))
            {
                int header = 14 + (media[13] & 7);
                await output.WriteAsync(media.AsMemory(0, header), timeout.Token);
                await output.WriteAsync(settings.InitializationPacket(nav), timeout.Token);
                if (scenario != "absent")
                {
                    // Future timestamps deliberately arrive before video; the
                    // filter must still pass early video and clear at stop time.
                    if (scenario != "late") await output.WriteAsync(Packet(start + 90000, false), timeout.Token);
                    await output.WriteAsync(Packet(start + (scenario == "late" ? 7u : 4u) * 90000, true), timeout.Token);
                }
                await output.WriteAsync(media.AsMemory(header), timeout.Token);
                var startup = Stopwatch.StartNew();
                bool ready;
                while (!(ready = output.Ready()) && startup.Elapsed < TimeSpan.FromSeconds(10)) await Task.Delay(50, timeout.Token);
                NativeChecks.Expect(ready, scenario + " publishes before stdin EOF, including sparse subtitles");
                await output.CompleteAsync(timeout.Token);
                NativeChecks.Expect(output.UsedSoftwareFallback == (scenario == "hardware-fallback"), scenario + " expected fallback behavior");
                if (OperatingSystem.IsWindows())
                    Console.WriteLine($"PLAYBACK BENCHMARK scenario={scenario} encoderCpuMs={output.Process.TotalProcessorTime.TotalMilliseconds:F0}");
            }
            string playlist = Path.Combine(dir, "index.m3u8");
            NativeChecks.Expect(File.ReadAllText(playlist).Contains("#EXT-X-ENDLIST"), scenario + " HLS completes");
            var values = new List<double>();
            foreach (double time in new[] { 0.2, 2.0, 3.5, 5.0, 6.5, 8.0, 9.5 })
            {
                // Sample inside the warped bitmap and average across the CRT RGB mask.
                byte[] pixel = await RunFfmpeg(ffmpeg, ["-i", playlist, "-ss", time.ToString(System.Globalization.CultureInfo.InvariantCulture),
                    "-vf", DvdTranscoder.UseCrtShaderPoc ? "scale=720:480,format=rgb24,crop=6:2:48:40" : "format=rgb24,crop=2:2:48:40", "-frames:v", "1", "-f", "rawvideo", "pipe:1"]);
                NativeChecks.Expect(pixel.Length == (DvdTranscoder.UseCrtShaderPoc ? 36 : 12), scenario + " complete frame at " + time);
                if (scenario == "palette-red" && time == 2)
                    NativeChecks.Expect(Enumerable.Range(0, 3).Select(c => pixel.Where((_, i) => i % 3 == c).Average(v => (double)v)).ToArray() is var rgb && rgb[0] > 150 && rgb[1] < 15 && rgb[2] < 15, "Replacement palette changes bitmap color without changing its pixels");
                values.Add(pixel.Where((_, i) => i % 3 == 0).Average(v => (double)v)); // Red: blue background=0, white overlay=255.
            }
            results[scenario] = values.ToArray();
        }
        bool White(string scenario, int index) => results[scenario][index] > (DvdTranscoder.UseCrtShaderPoc ? 150 : 240);
        NativeChecks.Expect(!White("enabled", 0) && White("enabled", 1) && !White("enabled", 2), "Ordinary bitmap starts and clears on time");
        NativeChecks.Expect(!White("forced-only", 1) && White("forced-only", 3) && !White("forced-only", 4), "Off hides ordinary text but displays and clears forced bitmap");
        NativeChecks.Expect(White("enabled", 3), "Enabled also shows forced bitmap");
        NativeChecks.Expect(results["absent"].All(v => v < 10), "Absent subtitle packets leave video transparent throughout");
        NativeChecks.Expect(!White("late", 0) && !White("late", 3) && White("late", 5) && !White("late", 6), "Late caption does not hold first video and clears");
        NativeChecks.Expect(results["hardware-fallback"].Zip(results["enabled"]).All(p => Math.Abs(p.First - p.Second) < 2), "Hardware startup fallback replays complete video and subtitle input");
        if (availableHardware is not null)
            NativeChecks.Expect(!White("hardware", 0) && White("hardware", 1) && !White("hardware", 2) && White("hardware", 3), "Hardware encoder preserves subtitle start/stop timing");
        string cancelDirectory = Path.Combine(root, "cancelled"); Directory.CreateDirectory(cancelDirectory);
        using var cancel = new CancellationTokenSource();
        using (var output = new DvdTranscoder(ffmpeg, cancelDirectory, 0, 0, cancel.Token, encoding:
            new DvdEncodingPlan("invalid_hardware_encoder", [], "", "Cancellation check"), useSlang: false))
        {
            cancel.Cancel();
            try { await output.WriteAsync(media, cancel.Token); throw new Exception("Playback cancellation ignored"); }
            catch (OperationCanceledException) { NativeChecks.Expect(!output.UsedSoftwareFallback, "Playback cancellation never starts software retry"); }
        }
        if (availableHardware is not null)
        {
            string dir = Path.Combine(root, "published-failure"); Directory.CreateDirectory(dir);
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
            using var output = new DvdTranscoder(ffmpeg, dir, 0, 0, timeout.Token, encoding: availableHardware, useSlang: false);
            await output.WriteAsync(media, timeout.Token);
            while (!output.Ready()) await Task.Delay(50, timeout.Token);
            output.Process.Kill(true); await output.Process.WaitForExitAsync(timeout.Token);
            try { await output.CompleteAsync(timeout.Token); throw new Exception("Injected failure was not reported"); }
            catch (IOException) { NativeChecks.Expect(!output.UsedSoftwareFallback, "Published playback is never restarted or rewound for software fallback"); }
        }
        Console.WriteLine(System.Text.Json.JsonSerializer.Serialize(results));
    }

    private static byte[] Packet(uint pts, bool forced)
    {
        // 32x16 white bitmap at (32,32), two interlaced RLE fields. Each
        // 0000 nibble sequence fills the rest of a row with palette index 0.
        byte[] spu = new byte[66]; spu[1] = 66; spu[3] = 36;
        byte[] controls = [0, 0, 0, 60, (byte)(forced ? 0 : 1),
            3, 0, 0, 4, 255, 255, 5, 2, 0, 63, 2, 0, 47, 6, 0, 4, 0, 20, 255,
            0, 175, 0, 60, 2, 255];
        controls.CopyTo(spu, 36);
        byte[] packet = new byte[15 + spu.Length]; packet[2] = 1; packet[3] = 0xbd;
        BinaryPrimitives.WriteUInt16BigEndian(packet.AsSpan(4), (ushort)(packet.Length - 6));
        packet[6] = 128; packet[7] = 128; packet[8] = 5;
        packet[9] = (byte)(0x21 | ((pts >> 29) & 14)); packet[10] = (byte)(pts >> 22);
        packet[11] = (byte)(1 | ((pts >> 14) & 254)); packet[12] = (byte)(pts >> 7); packet[13] = (byte)(1 | ((pts << 1) & 254));
        packet[14] = 0x20; spu.CopyTo(packet, 15); return packet;
    }

    private static uint VideoTimestamp(byte[] data)
    {
        for (int i = 0; i + 14 < data.Length;)
        {
            if (data[i] != 0 || data[i + 1] != 0 || data[i + 2] != 1) throw new Exception("Malformed generated MPEG");
            if (data[i + 3] == 0xba) { i += 14 + (data[i + 13] & 7); continue; }
            if (data[i + 3] == 0xe0 && (data[i + 7] & 128) != 0)
                return ((uint)(data[i + 9] >> 1) & 7) << 30 | (uint)data[i + 10] << 22 |
                    (uint)(data[i + 11] >> 1) << 15 | (uint)data[i + 12] << 7 | (uint)(data[i + 13] >> 1);
            i += 6 + BinaryPrimitives.ReadUInt16BigEndian(data.AsSpan(i + 4));
        }
        throw new Exception("No generated video timestamp");
    }

    private static async Task<byte[]> RunFfmpeg(string ffmpeg, string[] args)
    {
        var start = new ProcessStartInfo(ffmpeg) { RedirectStandardOutput = true, RedirectStandardError = true, UseShellExecute = false, CreateNoWindow = true };
        start.ArgumentList.Add("-v"); start.ArgumentList.Add("error");
        foreach (string arg in args) start.ArgumentList.Add(arg);
        using var process = Process.Start(start)!;
        using var output = new MemoryStream();
        var read = process.StandardOutput.BaseStream.CopyToAsync(output); var error = process.StandardError.ReadToEndAsync();
        try { await process.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(30)); await read; }
        finally { if (!process.HasExited) { process.Kill(true); await process.WaitForExitAsync(); } }
        if (process.ExitCode != 0) throw new Exception(await error);
        return output.ToArray();
    }
}
