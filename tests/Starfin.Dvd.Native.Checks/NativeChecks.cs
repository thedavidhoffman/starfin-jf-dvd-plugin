using System.Buffers.Binary;

static class NativeChecks
{
    public static int Count;
    public static void Expect(bool condition, string reason) { if (!condition) throw new Exception(reason); Count++; }
    private static void Reject(Action action, string reason)
    { try { action(); } catch (IOException) { Count++; return; } throw new Exception(reason); }
    public static void Run()
    {
        string colors = ReadAndValidatePalette();
        ValidateSubpictureSelection(colors);
        var selected = EncodeInitializationPacket(colors);
        PreserveOverlayAndAudioAcrossEncoders(selected);
        DvdEngine.CheckOverlayBoundaries(colors);
    }

    private static string ReadAndValidatePalette()
    {
        byte[] palette = new byte[64];
        for (int i = 0; i < 16; i++) BinaryPrimitives.WriteUInt32LittleEndian(palette.AsSpan(i * 4), i == 0 ? 0x00108080u : 0x00eb8080u);
        string colors = DvdSubpicture.ReadPalette(palette);
        Expect(colors.Split(',')[0] == "000000" && colors.Split(',')[1] == "ffffff", "BT.601 black and white");
        BinaryPrimitives.WriteUInt32LittleEndian(palette, 0x00286df0u);
        Expect(DvdSubpicture.ReadPalette(palette).Split(',')[0] == "0000fe", "DVD Cr/Cb order produces blue");
        Reject(() => DvdSubpicture.ReadPalette(new byte[63]), "Reject truncated CLUT");
        return colors;
    }

    private static void ValidateSubpictureSelection(string colors)
    {
        Expect(DvdSubpicture.Select(-1, null, true) is null, "No stream sentinel");
        Expect(DvdSubpicture.Select(0, null, false) is null, "Menu overlays stay in menu renderer");
        Expect(DvdSubpicture.Select(-128, colors, true) is { Stream: 0, ForcedOnly: true }, "Signed hide flag must preserve forced displays");
        Expect(DvdSubpicture.Select(31, colors, true) is { Stream: 31, ForcedOnly: false }, "Highest physical stream");
        Reject(() => DvdSubpicture.Select(0, null, true), "Missing palette cannot be guessed");
        Reject(() => DvdSubpicture.Select(64, colors, true), "Invalid selection flags");
    }

    private static DvdSubpicture EncodeInitializationPacket(string colors)
    {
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
        return selected;
    }

    private static void PreserveOverlayAndAudioAcrossEncoders(DvdSubpicture selected)
    {
        string[] a = DvdTranscoder.EncoderArguments(1, 0, selected).ToArray();
        Expect(a.Contains("0:i:0x81?"), "Commentary audio selection retained");
        Expect(a.Any(x => x.Contains("[0:i:0x3f]overlay")), "Physical subtitle mapping, not ordinal");
        Expect(!a.Contains("-vf") && a.Contains("[dvdVideo]"), "Single deinterlace/overlay video chain");
        string[] hidden = DvdTranscoder.EncoderArguments(0, 0, selected with { ForcedOnly = true }).ToArray();
        Expect(hidden[Array.IndexOf(hidden, "-forced_subs_only") + 1] == "1", "Decoder filters non-forced captions when off");
        string[] absent = DvdTranscoder.EncoderArguments(-1, 65535).ToArray();
        Expect(absent.Contains("-an") && !absent.Contains("-vf") && absent.Contains("-filter_complex"), "Silent CRT path without subtitles");
        foreach (string backend in new[] { "qsv", "nvenc", "amf", "vaapi" })
        {
            var plan = Starfin.Dvd.DvdEncodingPolicy.Candidate(new(backend, true), backend != "vaapi", backend == "vaapi");
            var hwArgs = DvdTranscoder.EncoderArguments(1, 0, selected, plan).ToArray();
            Expect(hwArgs.Contains(plan.Encoder) && !hwArgs.Contains("libx264") && !hwArgs.Contains("-crf") && !hwArgs.Contains("-hwaccel"), backend + " uses hardware encoding only");
            Expect(hwArgs.Contains("0:i:0x81?") && hwArgs.Any(a => a.Contains("repeatlast=0" + plan.FilterSuffix + "[dvdVideo]")), backend + " preserves software overlay and audio selection");
            Expect(hwArgs[Array.IndexOf(hwArgs, "-bf") + 1] == "0" && hwArgs.Contains("expr:gte(t,n_forced*2)"), backend + " preserves no B frames and forced keyframe schedule");
        }
    }
}
