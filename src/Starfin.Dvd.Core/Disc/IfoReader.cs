using System.Buffers.Binary;
using System.Text;

namespace Starfin.Dvd;

// Read-only, bounded subset of DVD IFO tables. Byte layout references are in .docs/iso-proof-of-concept.md.
public enum IfoReadPolicy { Strict, PreserveAuthoredAnomalies }

public sealed class IfoReader(byte[] data, IfoReadPolicy policy = IfoReadPolicy.Strict, Action<string>? warning = null)
{
    private int lower, upper = data.Length;

    // Tolerance applies only to known authored anomalies, never to structural bounds.
    private void Anomaly(string message)
    {
        if (policy == IfoReadPolicy.Strict) throw new InvalidDataException(message);
        warning?.Invoke(message);
    }

    private IfoReader Slice(int start, int length)
    {
        Bytes(start, length);
        return new(data, policy, warning) { lower = start, upper = checked(start + length) };
    }

    public IfoReader Table(int start, int entrySize)
    {
        Bytes(start, 8);
        uint last = U32(start + 4);
        if (last >= int.MaxValue) throw new InvalidDataException("IFO table size exceeds limit.");
        var table = Slice(start, (int)last + 1);
        table.Bytes(start, checked(8 + U16(start) * entrySize));
        return table;
    }

    private int TableTarget(int start, int directoryEnd, uint offset, bool allowEnd = false)
    {
        long target = (long)start + offset;
        if (target < directoryEnd || target > upper || target == upper && !allowEnd) throw new InvalidDataException("IFO table reference leaves its payload.");
        return (int)target;
    }

    public ReadOnlySpan<byte> Bytes(int offset, int count)
    {
        if (offset < lower || count < 0 || offset > upper - count)
            throw new InvalidDataException($"IFO range outside containing structure: {offset}+{count}/[{lower},{upper})");
        return data.AsSpan(offset, count);
    }
    public int U8(int o) => Bytes(o, 1)[0];
    public int U16(int o) => BinaryPrimitives.ReadUInt16BigEndian(Bytes(o, 2));
    public uint U32(int o) => BinaryPrimitives.ReadUInt32BigEndian(Bytes(o, 4));
    public int SectorPointer(int o) => checked((int)U32(o) * 2048);
    public string Hex(int o, int n) => Convert.ToHexString(Bytes(o, n));
    public void Expect(string signature)
    {
        if (Encoding.ASCII.GetString(Bytes(0, 12)) != signature)
            throw new InvalidDataException($"Expected {signature} IFO signature.");
    }
    public string? Language(int o)
    {
        var s = Encoding.ASCII.GetString(Bytes(o, 2));
        return s.All(c => c is >= 'a' and <= 'z') ? s : null;
    }
    public static double DvdTime(ReadOnlySpan<byte> b)
    {
        if (b.Length < 4) throw new InvalidDataException("Truncated DVD time.");
        static int Bcd(int v)
        {
            if ((v & 15) > 9 || (v >> 4) > 9) throw new InvalidDataException("Invalid BCD time.");
            return (v >> 4) * 10 + (v & 15);
        }
        var m = Bcd(b[1]); var s = Bcd(b[2]); var frames = Bcd(b[3] & 63);
        double fps = (b[3] >> 6) switch { 1 => 25, 3 => 30000d / 1001, _ => 0 };
        if (m > 59 || s > 59 || (fps == 0 && frames != 0) || (fps > 0 && frames >= Math.Ceiling(fps)))
            throw new InvalidDataException("Invalid DVD time fields.");
        return Math.Round(Bcd(b[0]) * 3600 + m * 60 + s + (fps > 0 ? frames / fps : 0), 6);
    }
    public VideoInfo Video(int offset)
    {
        var a = U8(offset); var b = U8(offset + 1);
        bool pal = ((a >> 4) & 3) == 1;
        int width = ((b >> 2) & 3) switch { 0 => 720, 1 => 704, _ => 352 };
        int height = pal ? 576 : 480;
        if (((b >> 2) & 3) == 3) height /= 2;
        return new(pal ? "PAL" : "NTSC", ((a >> 2) & 3) == 3 ? "16:9" : "4:3", width, height);
    }
    public List<AudioTrack> Audio()
    {
        int n = U8(0x203);
        if (n > 8) throw new InvalidDataException("Too many audio streams.");
        return Enumerable.Range(0, n).Select(i => {
            int o = 0x204 + i * 8;
            string codec = (U8(o) >> 5) switch { 0 => "AC-3", 2 => "MPEG-1", 3 => "MPEG-2", 4 => "LPCM", 6 => "DTS", 7 => "SDDS", _ => "unknown" };
            int frequency = ((U8(o + 1) >> 4) & 3) switch { 0 => 48000, 1 => 96000, _ => 0 };
            return new AudioTrack(i + 1, codec, Language(o + 2), (U8(o + 1) & 7) + 1, frequency, U8(o + 5), Hex(o, 8));
        }).ToList();
    }
    public List<SubtitleTrack> Subtitles()
    {
        int n = U8(0x255);
        if (n > 32) throw new InvalidDataException("Too many subtitle streams.");
        return Enumerable.Range(0, n).Select(i => new SubtitleTrack(i + 1, Language(0x256 + i * 6 + 2),
            U8(0x256 + i * 6 + 5), Hex(0x256 + i * 6, 6))).ToList();
    }
    public Pgc ProgramChain(int o, int number, int entry = 0, bool menu = false)
    {
        Bytes(o, 236);
        int programs = U8(o + 2), cells = U8(o + 3);
        int commandOffset = U16(o + 228), mapOffset = U16(o + 230), cellOffset = U16(o + 232), positionOffset = U16(o + 234);
        if ((programs > 0 && mapOffset == 0) || (cells > 0 && (cellOffset == 0 || positionOffset == 0)))
            throw new InvalidDataException("Missing PGC table offset.");
        void Payload(int offset, int length)
        {
            if (length == 0) return;
            if (offset < 236) throw new InvalidDataException("PGC payload overlaps its header.");
            Bytes(checked(o + offset), length);
        }
        Payload(mapOffset, programs); Payload(cellOffset, cells * 24); Payload(positionOffset, cells * 4);
        if (commandOffset != 0) Payload(commandOffset, 8);
        var parsedCells = new List<Cell>();
        for (int i = 0; i < cells; i++)
        {
            int c = o + cellOffset + i * 24, p = o + positionOffset + i * 4;
            uint first = U32(c + 8), last = U32(c + 20);
            if (last < first)
            {
                string message = $"Reversed cell sector range in PGC {number} at IFO offset {o}, cell {i + 1}: first {first}, last {last}. Authored cell retained; range cannot be extracted.";
                Anomaly(message);
            }
            parsedCells.Add(new(i + 1, DvdTime(Bytes(c + 4, 4)), first, last, U16(p), U8(p + 3),
                (U8(c) >> 4) & 3, U8(c) >> 6, U8(c + 2), U8(c + 3)));
        }
        var starts = Bytes(o + mapOffset, programs).ToArray().Select(x => (int)x).ToList();
        if (starts.Any(x => x < 1 || x > cells))
        {
            string message = $"Invalid program cell mapping in PGC {number} at IFO offset {o}: [{string.Join(",", starts)}], {cells} cells.";
            // Preserve authored program numbers; never guess a replacement cell.
            Anomaly(message);
        }
        List<string> pre = [], post = [], cellCommands = [];
        if (commandOffset != 0)
        {
            int c = o + commandOffset;
            int preCount = U16(c), postCount = U16(c + 2), cellCount = U16(c + 4);
            Bytes(c + 8, checked((preCount + postCount + cellCount) * 8));
            int cursor = c + 8;
            List<string> ReadCommands(int count)
            {
                if (count > 255) throw new InvalidDataException("Too many VM commands.");
                var result = new List<string>();
                for (int i = 0; i < count; i++, cursor += 8) result.Add(Hex(cursor, 8));
                return result;
            }
            pre = ReadCommands(preCount); post = ReadCommands(postCount); cellCommands = ReadCommands(cellCount);
        }
        return new() {
            Number = number, EntryId = entry,
            EntryMenu = menu && (entry & 128) != 0 ? (entry & 15) switch {
                2 => "title", 3 => "root", 4 => "subpicture", 5 => "audio", 6 => "angle", 7 => "chapter", _ => "unknown"
            } : null,
            Seconds = DvdTime(Bytes(o + 4, 4)), Next = U16(o + 156), Previous = U16(o + 158), GoUp = U16(o + 160),
            StillSeconds = U8(o + 162), PlaybackMode = U8(o + 163), ProgramStartCells = starts, Cells = parsedCells,
            AudioMappings = Enumerable.Range(0, 8).Where(i => (U16(o + 12 + i * 2) & 0x8000) != 0)
                .Select(i => new StreamMapping(i + 1, Hex(o + 12 + i * 2, 2))).ToList(),
            SubtitleMappings = Enumerable.Range(0, 32).Where(i => (U32(o + 28 + i * 4) & 0x80000000) != 0)
                .Select(i => new StreamMapping(i + 1, Hex(o + 28 + i * 4, 4))).ToList(),
            PaletteYCrCb = Enumerable.Range(0, 16).Select(i => Hex(o + 164 + i * 4, 4)).ToList(),
            PreCommands = pre, PostCommands = post, CellCommands = cellCommands
        };
    }
    public List<Pgc> PgcTable(int start, bool menu = false)
    {
        if (start == 0) return [];
        var table = Table(start, 8);
        int count = table.U16(start), directoryEnd = start + 8 + count * 8;
        var result = new List<Pgc>();
        for (int i = 0; i < count; i++)
        {
            int p = start + 8 + i * 8;
            result.Add(table.ProgramChain(table.TableTarget(start, directoryEnd, table.U32(p + 4)), i + 1, table.U8(p), menu));
        }
        return result;
    }
    public List<MenuLanguage> Menus(int start)
    {
        if (start == 0) return [];
        var table = Table(start, 8);
        int count = table.U16(start), directoryEnd = start + 8 + count * 8;
        var result = new List<MenuLanguage>();
        for (int i = 0; i < count; i++)
        {
            int p = start + 8 + i * 8;
            result.Add(new(table.Language(p) ?? "und", table.U8(p + 3), table.PgcTable(table.TableTarget(start, directoryEnd, table.U32(p + 4)), true)));
        }
        return result;
    }
    public List<Chapter> Chapters(int titleWithinSet, List<Pgc> pgcs)
    {
        int t = SectorPointer(0xc8);
        if (t == 0 || titleWithinSet < 1 || titleWithinSet > U16(t)) throw new InvalidDataException("Invalid title chapter table.");
        var table = Table(t, 4);
        int count = table.U16(t), directoryEnd = t + 8 + count * 4;
        var offsets = Enumerable.Range(0, count).Select(i => table.TableTarget(t, directoryEnd, table.U32(t + 8 + i * 4), allowEnd: true)).ToArray();
        if (!offsets.SequenceEqual(offsets.Order())) throw new InvalidDataException("Unordered chapter table offsets.");
        int start = offsets[titleWithinSet - 1];
        int end = titleWithinSet == count ? table.upper : offsets[titleWithinSet];
        if (end < start || (end - start) % 4 != 0) throw new InvalidDataException("Invalid chapter range.");
        table.Bytes(start, end - start);
        var result = new List<Chapter>();
        for (int p = start; p < end; p += 4)
        {
            int pgcNumber = table.U16(p), program = table.U16(p + 2);
            var pgc = pgcs.SingleOrDefault(x => x.Number == pgcNumber) ?? throw new InvalidDataException("Invalid chapter PGC.");
            if (program < 1 || program > pgc.ProgramStartCells.Count) throw new InvalidDataException("Invalid chapter program.");
            int startCell = pgc.ProgramStartCells[program - 1];
            if (startCell < 1 || startCell > pgc.Cells.Count)
            {
                string message = $"Invalid program cell mapping for title {titleWithinSet}, PGC {pgcNumber}, program {program}: cell {startCell}. Chapter timing unavailable.";
                Anomaly(message);
                result.Add(new(result.Count + 1, pgcNumber, program, startCell, null));
                continue;
            }
            double? seconds = pgc.Cells.Any(c => c.BlockType != 0 || c.LastSector < c.FirstSector) || pgc.PlaybackMode != 0 ? null :
                Math.Round(pgc.Cells.Where(c => c.Number < startCell).Sum(c => c.Seconds), 6);
            result.Add(new(result.Count + 1, pgcNumber, program, startCell, seconds));
        }
        return result;
    }
}
