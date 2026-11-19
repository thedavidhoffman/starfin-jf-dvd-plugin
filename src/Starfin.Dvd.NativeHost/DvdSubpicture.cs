using System.Buffers.Binary;

/// <summary>Immutable DVD overlay selection and its decoder initialization.</summary>
sealed record DvdSubpicture(int Stream, bool ForcedOnly, string Palette)
{
    public static DvdSubpicture? Select(int selection, string? palette, bool titleDomain)
    {
        // libdvdnav returns the physical stream for the original/anamorphic
        // raster (mode 0). Blend before display-aspect expansion, not letterbox.
        // The return is a signed byte: bit 7 means forced-only, not absent.
        int value = unchecked((byte)selection);
        if (!titleDomain || value == 255) return null;
        if ((value & 0x60) != 0) throw new IOException("Invalid DVD subpicture selection.");
        if (palette is null) throw new IOException("DVD subpicture palette is unavailable.");
        return new(value & 31, (value & 128) != 0, palette);
    }

    public static string ReadPalette(ReadOnlySpan<byte> data)
    {
        // DVD subtitles and info-text overlays are indexed bitmaps, not text to
        // restyle. Their PGC palette arrives out-of-band from libdvdnav; raw VOB
        // packets alone cannot give FFmpeg the authored colors.
        if (data.Length != 64) throw new IOException("Invalid DVD subpicture palette.");
        var colors = new string[16];
        for (int i = 0; i < colors.Length; i++)
        {
            uint color = BinaryPrimitives.ReadUInt32LittleEndian(data.Slice(i * 4, 4));
            // libdvdnav CLUT entries are 0x00YYCrCb, studio-range BT.601.
            double y = ((color >> 16) & 255) - 16.0;
            double cr = ((color >> 8) & 255) - 128.0, cb = (color & 255) - 128.0;
            static int Channel(double v) => Math.Clamp((int)Math.Round(v), 0, 255);
            colors[i] = $"{Channel(1.164383 * y + 1.596027 * cr):x2}{Channel(1.164383 * y - .812968 * cr - .391762 * cb):x2}{Channel(1.164383 * y + 2.017232 * cb):x2}";
        }
        return string.Join(',', colors);
    }

    public byte[] InitializationPacket(ReadOnlySpan<byte> nav)
    {
        // A stop-display SPU declares even a sparse/absent stream to the MPEG
        // demuxer. It contains no bitmap and changes no authored packet or PTS.
        // FFmpeg's subtitle/video heartbeat then supplies transparent frames.
        // Without this declaration, sparse info text may appear after stream
        // probing ends, leaving the selected overlay unavailable at startup.
        uint pts = PresentationTime(nav);
        byte[] packet = [0, 0, 1, 0xbd, 0, 19, 0x80, 0x80, 5,
            (byte)(0x21 | ((pts >> 29) & 14)), (byte)(pts >> 22),
            (byte)(1 | ((pts >> 14) & 254)), (byte)(pts >> 7), (byte)(1 | ((pts << 1) & 254)),
            (byte)(0x20 + Stream),
            0, 10, 0, 4, 0, 0, 0, 4, 2, 0xff];
        return packet;
    }

    private static uint PresentationTime(ReadOnlySpan<byte> nav)
    {
        for (int offset = 0; offset + 6 <= nav.Length;)
        {
            if (nav[offset] != 0 || nav[offset + 1] != 0 || nav[offset + 2] != 1) break;
            byte code = nav[offset + 3];
            if (code == 0xba)
            {
                if (offset + 14 > nav.Length) break;
                offset += 14 + (nav[offset + 13] & 7); continue;
            }
            int length = BinaryPrimitives.ReadUInt16BigEndian(nav.Slice(offset + 4, 2));
            if (offset + 6 + length > nav.Length) break;
            // PCI private_stream_2, substream 0; general-info vobu_s_ptm.
            if (code == 0xbf && length >= 17 && nav[offset + 6] == 0)
                return BinaryPrimitives.ReadUInt32BigEndian(nav.Slice(offset + 19, 4));
            offset += 6 + length;
        }
        throw new IOException("DVD NAV presentation timestamp is unavailable.");
    }
}
