using System.Buffers.Binary;
using System.Diagnostics;
using System.Text.Json;

NativeChecks.Run();
if (args.Length == 3 && args[0] == "--ffmpeg")
    await EncodingChecks.Run(Path.GetFullPath(args[1]), Path.GetFullPath(args[2]));
if (args.Length == 4)
{
    // Explicit fixture inputs only; never discovers or touches installed data.
    string folder = Path.GetFullPath(args[3]); Directory.CreateDirectory(folder);
    using var config = JsonDocument.Parse(JsonSerializer.Serialize(new { iso = Path.GetFullPath(args[0]), ffmpeg = Path.GetFullPath(args[1]), output = folder }));
    using var engine = new DvdEngine(config.RootElement);
    await engine.CheckRobotsOverlay(args[2], folder);
}
Console.WriteLine($"Native overlay checks passed: {NativeChecks.Count}");

static class NativeChecks
{
    public static int Count;
    public static void Expect(bool condition, string reason) { if (!condition) throw new Exception(reason); Count++; }
    private static void Reject(Action action, string reason)
    { try { action(); } catch (IOException) { Count++; return; } throw new Exception(reason); }
    public static void Run()
    {
        byte[] palette = new byte[64];
        for (int i = 0; i < 16; i++) BinaryPrimitives.WriteUInt32LittleEndian(palette.AsSpan(i * 4), i == 0 ? 0x00108080u : 0x00eb8080u);
        string colors = DvdSubpicture.ReadPalette(palette);
        Expect(colors.Split(',')[0] == "000000" && colors.Split(',')[1] == "ffffff", "BT.601 black and white");
        BinaryPrimitives.WriteUInt32LittleEndian(palette, 0x00286df0u);
        Expect(DvdSubpicture.ReadPalette(palette).Split(',')[0] == "0000fe", "DVD Cr/Cb order produces blue");
        Reject(() => DvdSubpicture.ReadPalette(new byte[63]), "Reject truncated CLUT");
        Expect(DvdSubpicture.Select(-1, null, true) is null, "No stream sentinel");
        Expect(DvdSubpicture.Select(0, null, false) is null, "Menu overlays stay in menu renderer");
        Expect(DvdSubpicture.Select(-128, colors, true) is { Stream: 0, ForcedOnly: true }, "Signed hide flag must preserve forced displays");
        Expect(DvdSubpicture.Select(31, colors, true) is { Stream: 31, ForcedOnly: false }, "Highest physical stream");
        Reject(() => DvdSubpicture.Select(0, null, true), "Missing palette cannot be guessed");
        Reject(() => DvdSubpicture.Select(64, colors, true), "Invalid selection flags");
        byte[] nav = new byte[23]; nav[2] = 1; nav[3] = 0xbf; nav[5] = 17;
        BinaryPrimitives.WriteUInt32BigEndian(nav.AsSpan(19), 0xf1234567);
        var selected = new DvdSubpicture(31, false, colors);
        byte[] packet = selected.InitializationPacket(nav);
        Expect(packet.Length == 25 && packet[3] == 0xbd && packet[14] == 0x3f, "Private-stream PES and physical substream");
        Expect(BinaryPrimitives.ReadUInt16BigEndian(packet.AsSpan(4)) == packet.Length - 6, "PES length");
        ulong pts = (((ulong)packet[9] >> 1) & 7) << 30 | (ulong)packet[10] << 22 |
            ((ulong)packet[11] >> 1) << 15 | (ulong)packet[12] << 7 | ((ulong)packet[13] >> 1);
        Expect(pts == 0xf1234567 && (packet[9] & packet[11] & packet[13] & 1) == 1, "Unsigned NAV timestamp survives PES encoding");
        Expect(packet[^2] == 2 && packet[^1] == 255, "Initialization only stops display");
        Reject(() => selected.InitializationPacket(new byte[2048]), "Missing NAV fails explicitly");
        string[] a = DvdTranscoder.EncoderArguments(1, 0, selected).ToArray();
        Expect(a.Contains("0:i:0x81?"), "Commentary audio selection retained");
        Expect(a.Any(x => x.Contains("[0:i:0x3f]overlay")), "Physical subtitle mapping, not ordinal");
        Expect(!a.Contains("-vf") && a.Contains("[dvdVideo]"), "Single deinterlace/overlay video chain");
        string[] hidden = DvdTranscoder.EncoderArguments(0, 0, selected with { ForcedOnly = true }).ToArray();
        Expect(hidden[Array.IndexOf(hidden, "-forced_subs_only") + 1] == "1", "Decoder filters non-forced captions when off");
        string[] absent = DvdTranscoder.EncoderArguments(-1, 65535).ToArray();
        Expect(absent.Contains("-an") && absent.Contains("-vf") && !absent.Contains("-filter_complex"), "No-subpicture/silent legacy path");
        DvdEngine.CheckOverlayBoundaries(colors);
    }
}

sealed partial class DvdEngine
{
    internal static void CheckOverlayBoundaries(string palette)
    {
        var first = new Point(7, [], 0, 2, 2, 1, Title: 6, Pgc: 5, Subtitle: 0, AudioFormat: 0, Palette: palette);
        NativeChecks.Expect(!EndsPlaybackUnit(first, first with { Sector = 99 }), "Normal NAV continues");
        NativeChecks.Expect(EndsPlaybackUnit(first, first with { Subtitle = 1 }), "Track change splits at NAV");
        NativeChecks.Expect(EndsPlaybackUnit(first, first with { Subtitle = -128 }), "Visibility change splits at NAV");
        NativeChecks.Expect(EndsPlaybackUnit(first, first with { Palette = palette.Replace("000000", "ff0000") }), "Palette change splits at NAV");
        NativeChecks.Expect(!EndsPlaybackUnit(first, first with { Event = 10 }), "CLUT events are not media and wait for NAV boundary");
        NativeChecks.Expect(EndsPlaybackUnit(first, first with { Event = 12 }), "Native hop invalidates playback unit");
    }

    internal async Task CheckRobotsOverlay(string mode, string folder)
    {
        async Task Send(string action, int? button = null)
        {
            using var json = JsonDocument.Parse(JsonSerializer.Serialize(new { action, button }));
            await Command(json.RootElement);
        }
        async Task Menu()
        { if (worker != null) await worker.WaitAsync(TimeSpan.FromSeconds(20)); NativeChecks.Expect(state == "menu", "Menu expected: " + state); }
        async Task Playing(int expectedStream, bool forced, int audio)
        {
            var watch = Stopwatch.StartNew();
            while (state is not ("playing" or "awaitingCompletion" or "failed") && watch.Elapsed < TimeSpan.FromSeconds(25)) await Task.Delay(50);
            NativeChecks.Expect(state is "playing" or "awaitingCompletion", "Playback readiness: " + state);
            NativeChecks.Expect(unchecked((byte)Native.dvdnav_get_active_spu_stream(handle)) == (expectedStream | (forced ? 128 : 0)), "Selected native subpicture");
            NativeChecks.Expect(Native.dvdnav_get_active_audio_stream(handle) == audio, "Selected audio preserved");
            string playlist = Path.Combine(folder, playback.ToString("N"), "index.m3u8");
            NativeChecks.Expect(File.ReadAllText(playlist).Contains("#EXTINF:"), "Published HLS");
            File.AppendAllText(Path.Combine(folder, "checks.log"), $"{mode} playback={playback:N} subtitle={expectedStream} forcedOnly={forced} audio={audio}\n");
        }
        await Send("start"); await Menu();
        int[] buttons = mode switch
        {
            "info" => [4, 8, 3, 6, 1], "subtitles" => [5, 1, 2],
            "commentary" => [4, 8, 2, 2, 4], "off" => [1],
            _ => throw new ArgumentException("Fixture mode must be info/subtitles/commentary/off")
        };
        for (int i = 0; i < buttons.Length; i++)
        { await Send("button", buttons[i]); if (i < buttons.Length - 1) await Menu(); }
        int stream = mode == "info" ? 1 : 0; bool forcedOnly = mode is "off" or "commentary"; int audio = mode == "commentary" ? 1 : 0;
        await Playing(stream, forcedOnly, audio);
        await Task.Delay(5000);
        string? savedPalette = savedMenu?.Palette;
        Guid oldPlayback = playback;
        await Send("returnToLastMenu"); await Menu();
        NativeChecks.Expect(subpicturePalette == savedPalette, "Return restores matching palette checkpoint");
        NativeChecks.Expect(playback == Guid.Empty, "Return invalidates old playback");
        // Activate the same authored start/resume button from the restored menu.
        await Send("button", buttons[^1]); await Playing(stream, forcedOnly, audio);
        NativeChecks.Expect(playback != oldPlayback, "New playback identity after return");
        await Send("stop");
        NativeChecks.Expect(encoder == null && worker!.IsCompleted, "Encoder/worker stopped");
    }
}
