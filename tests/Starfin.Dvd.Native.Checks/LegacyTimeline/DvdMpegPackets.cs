// Historical timeline comparison harness; not compiled into the native host.
/// <summary>Allocation-free traversal of length-delimited MPEG-2 PES packets in a DVD sector.</summary>
ref struct DvdMpegPackets
{
    private readonly ReadOnlySpan<byte> data;
    private int next;
    internal string? Error { get; private set; }
    internal int Stream { get; private set; }
    internal uint? Timestamp { get; private set; }

    internal DvdMpegPackets(ReadOnlySpan<byte> data)
    {
        this.data = data;
        next = 0; Stream = 0; Timestamp = null; Error = null;
        if (data.Length < 14 || data[0] != 0 || data[1] != 0 || data[2] != 1 || data[3] != 0xba || (data[4] & 0xc0) != 0x40)
            Error = "invalid-pack-header";
        else
        {
            next = 14 + (data[13] & 7);
            if (next > data.Length) Error = "truncated-pack-stuffing";
        }
    }

    internal bool MoveNext()
    {
        if (Error is not null || next >= data.Length) return false;
        int i = next; Timestamp = null;
        if (i + 4 > data.Length || data[i] != 0 || data[i + 1] != 0 || data[i + 2] != 1) return Invalid("invalid-pes-boundary");
        Stream = data[i + 3];
        if (Stream == 0xb9) { next = data.Length; return false; }
        if (Stream < 0xbb || i + 6 > data.Length) return Invalid("invalid-pes-header");
        int length = (data[i + 4] << 8) | data[i + 5];
        next = i + 6 + length;
        if (length == 0 || next > data.Length) return Invalid("invalid-pes-length");
        if (Stream != 0xbd && Stream is not (>= 0xc0 and <= 0xef)) return true;
        if (length < 3 || (data[i + 6] & 0xc0) != 0x80 || i + 9 + data[i + 8] > next) return Invalid("invalid-mpeg2-pes-header");
        int flags = data[i + 7] >> 6;
        if (flags == 0) return true;
        if (flags == 1 || data[i + 8] < (flags == 3 ? 10 : 5) ||
            (data[i + 9] >> 4) != flags || (data[i + 9] & 1) == 0 ||
            (data[i + 11] & 1) == 0 || (data[i + 13] & 1) == 0) return Invalid("invalid-pes-timestamp");
        if (Stream == 0xbd)
        {
            int payload = i + 9 + data[i + 8];
            if (payload >= next || data[payload] is not (>= 0x80 and <= 0xaf)) return true;
            Stream = 0x100 + data[payload];
        }
        Timestamp = unchecked((uint)(((long)(data[i + 9] & 14) << 29) | ((long)data[i + 10] << 22) |
            ((long)(data[i + 11] & 254) << 14) | ((long)data[i + 12] << 7) | ((uint)data[i + 13] >> 1)));
        return true;
    }

    private bool Invalid(string reason) { Error = reason; return false; }
}
