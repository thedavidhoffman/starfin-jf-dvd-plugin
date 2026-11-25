static class AudioStartupChecks
{
    internal static void Run()
    {
        byte[] ac3 = [0, 0, 1, 0xbd, 0, 10, 0x80, 0, 5, 1, 2, 3, 4, 5, 0x80, 0, 0, 0];
        for (int split = 0; split <= ac3.Length; split++)
        {
            using var probe = new DvdAudioStartup(0x80);
            probe.Append(ac3.AsSpan(0, split)); probe.Append(ac3.AsSpan(split));
            NativeChecks.Expect(probe.Found && probe.Decided && probe.Bytes.Span.SequenceEqual(ac3),
                $"Selected audio PES split at {split} preserves exact input bytes");
        }
        using var commentary = new DvdAudioStartup(0x81);
        commentary.Append(ac3);
        NativeChecks.Expect(!commentary.Found && !commentary.Decided, "Other audio track does not satisfy selected commentary stream");
        using var mpeg = new DvdAudioStartup(0xc0);
        mpeg.Append([0, 0, 1, 0xc0, 0, 4, 0x80, 0, 0, 1]);
        NativeChecks.Expect(mpeg.Found, "MPEG audio stream recognized");
        foreach (int id in new[] { 0x88, 0xa0 })
        {
            using var probe = new DvdAudioStartup(id);
            byte[] packet = (byte[])ac3.Clone(); packet[14] = (byte)id;
            probe.Append(packet);
            NativeChecks.Expect(probe.Found, $"Private audio substream {id:x} recognized");
        }
        using var silent = new DvdAudioStartup(0x80);
        silent.Append([0, 0, 1, 0xe0, 0, 4, 0x80, 0, 0, 1]);
        NativeChecks.Expect(!silent.Decided, "Video-only prefix does not prove absence before end of unit");
        using var limited = new DvdAudioStartup(0x80);
        int consumed = limited.Append(new byte[DvdAudioStartup.Limit + 1]);
        NativeChecks.Expect(consumed == DvdAudioStartup.Limit && limited.Decided && !limited.Found,
            "Probe limit remains bounded and inconclusive rather than claiming absent audio");
    }
}

sealed partial class DvdEngine
{
    internal static void CheckPlaybackUnitBoundaries()
    {
        var first = new Point(DvdNavigationEvent.NavPacket, [], 0, Vts: 1, Domain: 2, Cell: 1, Title: 1, Pgc: 1, Audio: 0, Subtitle: -1, AudioFormat: 0);
        NativeChecks.Expect(!EndsPlaybackUnit(first, first with { Cell = 2, NavStart = 0, NavEnd = 45000 }), "Cell timestamp reset alone does not end the title");
        NativeChecks.Expect(EndsPlaybackUnit(first, first with { Title = 2 }), "Next authored title ends the current transport unit");
        NativeChecks.Expect(EndsPlaybackUnit(first, first with { Domain = 8, Title = 0 }), "Authored menu return ends title transport");
        NativeChecks.Expect(EndsPlaybackUnit(first, first with { Audio = -1 }), "Audio disappearance creates a fresh transport unit");
        NativeChecks.Expect(EndsPlaybackUnit(first with { Audio = -1 }, first), "Audio return creates a fresh transport unit");
        foreach (int ev in new[] { DvdNavigationEvent.Stop, DvdNavigationEvent.Still, DvdNavigationEvent.Wait })
            NativeChecks.Expect(EndsPlaybackUnit(first, first with { Event = ev }), $"Terminal navigation event {ev} ends the unit for viewer completion");
    }
}
