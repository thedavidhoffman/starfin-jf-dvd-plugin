using System.Buffers.Binary;
using System.IO.Compression;

namespace Starfin.Dvd;

/// <summary>Small RGBA PNG writer; avoids OS-specific graphics dependencies in scanning.</summary>
internal static class HighlightPng
{
    private static readonly uint[] CrcTable = Enumerable.Range(0, 256).Select(value =>
    {
        uint crc = (uint)value;
        for (int bit = 0; bit < 8; bit++) crc = (crc & 1) != 0 ? (crc >> 1) ^ 0xedb88320 : crc >> 1;
        return crc;
    }).ToArray();
    public static void Write(string path, int width, int height, byte[] rgba, CancellationToken token)
    {
        if (width is < 1 or > 2048 || height is < 1 or > 2048 || rgba.Length != width * height * 4)
            throw new InvalidDataException("Highlight atlas exceeds texture bounds.");
        using var compressed = new MemoryStream();
        using (var zlib = new ZLibStream(compressed, CompressionLevel.Optimal, leaveOpen: true))
            for (int y = 0; y < height; y++)
            {
                token.ThrowIfCancellationRequested();
                zlib.WriteByte(0); zlib.Write(rgba, y * width * 4, width * 4);
            }
        using var file = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.None);
        file.Write([137, 80, 78, 71, 13, 10, 26, 10]);
        byte[] header = new byte[13];
        BinaryPrimitives.WriteInt32BigEndian(header, width);
        BinaryPrimitives.WriteInt32BigEndian(header.AsSpan(4), height);
        header[8] = 8; header[9] = 6;
        Chunk(file, "IHDR"u8, header); Chunk(file, "IDAT"u8, compressed.ToArray()); Chunk(file, "IEND"u8, []);
    }
    private static void Chunk(Stream output, ReadOnlySpan<byte> kind, ReadOnlySpan<byte> data)
    {
        Span<byte> number = stackalloc byte[4];
        BinaryPrimitives.WriteInt32BigEndian(number, data.Length); output.Write(number); output.Write(kind); output.Write(data);
        uint crc = uint.MaxValue;
        foreach (byte value in kind) crc = Update(crc, value);
        foreach (byte value in data) crc = Update(crc, value);
        BinaryPrimitives.WriteUInt32BigEndian(number, ~crc); output.Write(number);
    }
    private static uint Update(uint crc, byte value)
    {
        return (crc >> 8) ^ CrcTable[(crc ^ value) & 255];
    }
}
