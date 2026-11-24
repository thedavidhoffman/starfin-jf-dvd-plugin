using System.Buffers.Binary;
using System.Text.Json;

namespace Starfin.Dvd;

public static class NavReader
{
    // Timings/sectors and current selection change during polling/loops. Only
    // the authored visual/button definition identifies a highlight variant.
    public static string HighlightKey(NavigationSnapshot navigation) => Convert.ToHexString(
        System.Security.Cryptography.SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(new
        { navigation.GroupCount, navigation.GroupDisplayTypesHex, navigation.HighlightColors, navigation.Buttons })));
    // PCI private_stream_2 payload: 60-byte general info, 36-byte angle info,
    // 22-byte highlight header, 24-byte color table, 36 18-byte button records.
    public static NavigationSnapshot? ParseSector(ReadOnlySpan<byte> sector, uint number)
    {
        // Walk pack/PES boundaries. Compressed video can contain apparent PCI start codes.
        int next = 0;
        while (next + 6 <= sector.Length)
        {
            int i = next;
            if (sector[i] != 0 || sector[i + 1] != 0 || sector[i + 2] != 1) return null;
            if (sector[i + 3] == 0xba)
            {
                if (i + 14 > sector.Length) throw new InvalidDataException($"Truncated pack header in sector {number}.");
                next = i + 14 + (sector[i + 13] & 7);
                continue;
            }
            if (sector[i + 3] == 0xb9) return null;
            int length = BinaryPrimitives.ReadUInt16BigEndian(sector.Slice(i + 4, 2));
            next = i + 6 + length;
            if (next > sector.Length) throw new InvalidDataException($"Truncated PES packet in sector {number}, offset {i}, length {length}.");
            if (sector[i + 3] != 0xbf || length == 0) continue;
            if (sector[i + 6] != 0 || length < 0x3d4) continue;
            var p = sector.Slice(i + 7, length - 1);
            int status = BinaryPrimitives.ReadUInt16BigEndian(p.Slice(96, 2)) & 3;
            int count = p[113] & 63, groups = (p[110] >> 4) & 3;
            if (status == 0 || count == 0) return null;
            if (groups == 0 || count > 36 / groups) throw new InvalidDataException("Invalid PCI button groups/count.");
            var buttons = new List<Button>();
            for (int g = 0; g < groups; g++)
            for (int b = 0; b < count; b++)
            {
                int o = 142 + (g * (36 / groups) + b) * 18;
                int x = p[o] << 16 | p[o + 1] << 8 | p[o + 2];
                int y = p[o + 3] << 16 | p[o + 4] << 8 | p[o + 5];
                int left = (x >> 12) & 1023, top = (y >> 12) & 1023;
                int right = x & 1023, bottom = y & 1023;
                if (right < left || bottom < top) throw new InvalidDataException("Invalid button rectangle.");
                buttons.Add(new(b + 1, g + 1, left, top, right - left + 1, bottom - top + 1,
                    p[o + 6] & 63, p[o + 7] & 63, p[o + 8] & 63, p[o + 9] & 63,
                    (y >> 22) != 0, x >> 22, Convert.ToHexString(p.Slice(o + 10, 8))));
            }
            var colors = new List<string>();
            for (int c = 0; c < 6; c++) colors.Add(Convert.ToHexString(p.Slice(118 + c * 4, 4)));
            return new(number, status, BinaryPrimitives.ReadUInt32BigEndian(p.Slice(98, 4)),
                BinaryPrimitives.ReadUInt32BigEndian(p.Slice(102, 4)), groups, Convert.ToHexString(p.Slice(110, 2)),
                p[112], p[116] & 63, p[117] & 63, colors, buttons);
        }
        return null;
    }
    public static List<NavigationSnapshot> Scan(Stream stream, uint firstSector, uint lastSector, CancellationToken cancellationToken = default)
    {
        var result = new List<NavigationSnapshot>();
        var seen = new HashSet<string>();
        var block = new byte[2048];
        stream.Position = checked((long)firstSector * 2048);
        for (long sector = firstSector; sector <= lastSector; sector++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            stream.ReadExactly(block);
            var snapshot = ParseSector(block, checked((uint)sector));
            if (snapshot is null) continue;
            // Retain changing actions/rectangles/colors, collapse repeated highlight timestamps.
            var key = JsonSerializer.Serialize(new { snapshot.GroupCount, snapshot.GroupDisplayTypesHex,
                snapshot.ButtonOffset, snapshot.ForcedSelect, snapshot.ForcedActivate, snapshot.HighlightColors, snapshot.Buttons });
            if (seen.Add(key)) result.Add(snapshot);
            if (result.Count > 4096) throw new InvalidDataException("Too many distinct menu states in a cell.");
        }
        return result;
    }
}
