/// <summary>
/// Holds a bounded startup prefix while looking for the selected DVD audio PES.
/// Only a complete playback unit proves absence; hitting the limit is inconclusive.
/// </summary>
sealed class DvdAudioStartup(int streamId) : IDisposable
{
    internal const int Limit = 16 * 1024 * 1024;
    private readonly MemoryStream prefix = new();
    private int scanned;
    internal bool Found { get; private set; }
    internal ReadOnlyMemory<byte> Bytes => prefix.GetBuffer().AsMemory(0, (int)prefix.Length);

    // Returns the consumed prefix length. Once decided, the caller starts the
    // pipeline and feeds both this exact prefix and the remainder of the write.
    internal int Append(ReadOnlySpan<byte> bytes)
    {
        int count = Math.Min(bytes.Length, Limit - (int)prefix.Length);
        prefix.Write(bytes[..count]);
        var data = prefix.GetBuffer().AsSpan(0, (int)prefix.Length);
        for (int i = scanned; i + 9 <= data.Length; i++)
        {
            if (data[i] != 0 || data[i + 1] != 0 || data[i + 2] != 1) continue;
            int packetId = data[i + 3];
            if (streamId >= 0xc0 && streamId <= 0xdf && packetId == streamId)
            { Found = true; break; }
            if (packetId != 0xbd || (data[i + 6] & 0xc0) != 0x80) continue;
            int payload = i + 9 + data[i + 8];
            int packetLength = (data[i + 4] << 8) | data[i + 5];
            if (packetLength < 4 + data[i + 8]) continue;
            if (payload < data.Length && data[payload] == streamId)
            { Found = true; break; }
        }
        // MPEG-2 PES headers contain up to 255 optional bytes. Retain enough
        // overlap to recognize a selected substream across arbitrary writes.
        scanned = Math.Max(0, data.Length - 264);
        return count;
    }

    internal bool Decided => Found || prefix.Length == Limit;
    public void Dispose() => prefix.Dispose();
}
