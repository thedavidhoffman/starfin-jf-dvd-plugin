using System.Buffers.Binary;

namespace Starfin.Dvd;

/// <summary>Bounded decoding of static DVD menu SPUs. Unknown/time-varying controls fail closed.</summary>
public static class DvdSubpictureDecoder
{
    public sealed record Bitmap(HighlightRect Bounds, byte[] Pixels);
    public sealed record StreamResult(Bitmap? Bitmap, string? Error, uint? StartPts90k = null);

    private sealed class Assembly
    {
        public readonly byte[] Buffer = new byte[65536];
        public int Count;
        public Bitmap? Bitmap;
        public string? Error;
        public bool SawStart;
        public uint? StartPts90k;
    }

    public static Dictionary<int, StreamResult> Read(Stream source, CancellationToken token, double? cellSeconds = null)
    {
        var streams = new Dictionary<int, Assembly>();
        byte[] sector = new byte[2048];
        while (source.Position < source.Length)
        {
            token.ThrowIfCancellationRequested();
            source.ReadExactly(sector);
            int pos = 0;
            while (pos + 6 <= sector.Length)
            {
                if (sector[pos] != 0 || sector[pos + 1] != 0 || sector[pos + 2] != 1)
                    throw new InvalidDataException("Invalid menu MPEG packet boundary.");
                int code = sector[pos + 3];
                if (code == 0xba)
                {
                    if (pos + 14 > sector.Length) throw new InvalidDataException("Truncated pack header.");
                    pos += 14 + (sector[pos + 13] & 7);
                    continue;
                }
                if (code == 0xb9) break;
                int end = pos + 6 + U16(sector, pos + 4);
                if (end > sector.Length) throw new InvalidDataException("Truncated menu PES packet.");
                if (code == 0xbd)
                {
                    if (pos + 9 > end || (sector[pos + 6] & 0xc0) != 0x80)
                        throw new InvalidDataException("Invalid menu private stream header.");
                    int payload = pos + 9 + sector[pos + 8];
                    if (payload >= end) throw new InvalidDataException("Missing menu private stream payload.");
                    int stream = sector[payload] - 0x20;
                    if (stream is >= 0 and < 32)
                    {
                        if (!streams.TryGetValue(stream, out var state)) streams[stream] = state = new();
                        if (!state.SawStart)
                        {
                            state.SawStart = true;
                            if ((sector[pos + 7] & 0x80) != 0 && sector[pos + 8] >= 5)
                            {
                                var pts = sector.AsSpan(pos + 9, 5);
                                if ((pts[0] & 1) != 0 && (pts[2] & 1) != 0 && (pts[4] & 1) != 0)
                                    state.StartPts90k = (uint)(((ulong)(pts[0] & 14) << 29) | ((ulong)pts[1] << 22)
                                        | ((ulong)(pts[2] & 254) << 14) | ((uint)pts[3] << 7) | ((uint)pts[4] >> 1));
                            }
                        }
                        if (state.Error is null)
                        {
                            try { Append(state, sector.AsSpan(payload + 1, end - payload - 1), token, cellSeconds); }
                            catch (InvalidDataException e) { state.Error = e.Message; state.Bitmap = null; }
                        }
                    }
                }
                pos = end;
            }
        }
        return streams.ToDictionary(x => x.Key, x => x.Value.Error is not null
            ? new StreamResult(null, x.Value.Error) : x.Value.Count != 0
            ? new StreamResult(null, "Incomplete menu subpicture packet.")
            : new StreamResult(x.Value.Bitmap, x.Value.Error, x.Value.StartPts90k));
    }

    private static void Append(Assembly state, ReadOnlySpan<byte> data, CancellationToken token, double? cellSeconds)
    {
        while (!data.IsEmpty)
        {
            int goal = state.Count < 2 ? 2 : U16(state.Buffer, 0);
            if (state.Count >= 2 && goal < 4) throw new InvalidDataException("Invalid menu subpicture length.");
            // The first two bytes establish length; never buffer the entire VOB.
            int take = Math.Min(goal - state.Count, data.Length);
            data[..take].CopyTo(state.Buffer.AsSpan(state.Count)); state.Count += take; data = data[take..];
            if (state.Count < 2 || state.Count != U16(state.Buffer, 0)) continue;
            Bitmap bitmap = Decode(state.Buffer.AsSpan(0, state.Count), token, cellSeconds);
            if (state.Bitmap is not null && (bitmap.Bounds != state.Bitmap.Bounds || !bitmap.Pixels.AsSpan().SequenceEqual(state.Bitmap.Pixels)))
                throw new InvalidDataException("Changing menu subpicture bitmap requires timed highlights.");
            state.Bitmap = bitmap; state.Count = 0;
        }
    }

    public static Bitmap Decode(ReadOnlySpan<byte> packet, CancellationToken token = default, double? cellSeconds = null)
    {
        if (packet.Length < 10 || U16(packet, 0) != packet.Length)
            throw new InvalidDataException("Invalid SPU packet size.");
        int control = U16(packet, 2);
        if (control < 4 || control + 4 >= packet.Length) throw new InvalidDataException("Invalid SPU control offset.");
        int next = control, topOffset = -1, bottomOffset = -1;
        HighlightRect? bounds = null;
        bool started = false;
        var seen = new HashSet<int>();
        // Accept separate immediate control sequences, but not delayed start/stop,
        // color-change regions, or animated masks that a static atlas cannot model.
        while (seen.Add(next))
        {
            if (next < control || next + 4 >= packet.Length)
                throw new InvalidDataException("Invalid SPU control chain.");
            int date = U16(packet, next);
            int following = U16(packet, next + 2), pos = next + 4;
            bool ended = false;
            while (pos < packet.Length)
            {
                int command = packet[pos++];
                if (command == 0xff) { ended = true; break; }
                // Some looping menu cells (e.g. Raiders) stop the otherwise
                // static SPU at their final frame. This is not an animated mask.
                // Allow only that terminal stop; earlier stops/delayed starts
                // still require synchronization and use rectangle fallback.
                if (command == 2 && cellSeconds is > 0 && date * 1024.0 / 90000 >= cellSeconds - .05
                    && following == next && pos < packet.Length && packet[pos] == 0xff) continue;
                if (date != 0) throw new InvalidDataException("Timed SPU controls require timed highlights.");
                if (command is 0 or 1) started = true;
                int length = command switch { 0 or 1 => 0, 3 or 4 => 2, 5 => 6, 6 => 4, _ => -1 };
                if (length < 0 || pos + length > packet.Length)
                    throw new InvalidDataException("Unsupported or truncated SPU control.");
                if (command == 5)
                {
                    int x = U24(packet, pos), y = U24(packet, pos + 3);
                    var value = new HighlightRect(x >> 12, y >> 12, (x & 4095) - (x >> 12) + 1, (y & 4095) - (y >> 12) + 1);
                    if (bounds is not null && bounds != value) throw new InvalidDataException("Changing SPU geometry.");
                    bounds = value;
                }
                if (command == 6)
                {
                    int a = U16(packet, pos), b = U16(packet, pos + 2);
                    if (topOffset != -1 && (topOffset != a || bottomOffset != b)) throw new InvalidDataException("Changing SPU field offsets.");
                    topOffset = a; bottomOffset = b;
                }
                pos += length;
            }
            if (!ended) throw new InvalidDataException("Unterminated SPU controls.");
            if (following == next) break;
            if (seen.Contains(following)) throw new InvalidDataException("Cyclic SPU controls.");
            next = following;
        }
        if (!started || bounds is not { Width: > 0, Height: > 0 } r || r.X + r.Width > 720 || r.Y + r.Height > 576
            || topOffset < 4 || bottomOffset < 4 || topOffset >= control || bottomOffset >= control)
            throw new InvalidDataException("Invalid SPU bitmap geometry or offsets.");
        byte[] pixels = new byte[r.Width * r.Height];
        for (int field = 0; field < 2; field++)
        {
            int nibble = (field == 0 ? topOffset : bottomOffset) * 2;
            for (int y = field; y < r.Height; y += 2)
            {
                token.ThrowIfCancellationRequested();
                for (int x = 0; x < r.Width;)
                {
                    int value = Nibble(packet, ref nibble, control);
                    if (value < 4) { value = value * 16 + Nibble(packet, ref nibble, control);
                        if (value < 16) { value = value * 16 + Nibble(packet, ref nibble, control);
                            if (value < 64) value = value * 16 + Nibble(packet, ref nibble, control); } }
                    int run = value >> 2;
                    if (run == 0) run = r.Width - x;
                    if (run > r.Width - x) throw new InvalidDataException("SPU run crosses a row.");
                    pixels.AsSpan(y * r.Width + x, run).Fill((byte)(value & 3)); x += run;
                }
                nibble += nibble & 1;
            }
        }
        return new(r, pixels);
    }
    private static int Nibble(ReadOnlySpan<byte> data, ref int index, int end)
    {
        if (index / 2 >= end) throw new InvalidDataException("SPU bitmap crosses control data.");
        int value = (data[index / 2] >> ((index & 1) == 0 ? 4 : 0)) & 15; index++; return value;
    }
    private static int U16(ReadOnlySpan<byte> b, int p) => BinaryPrimitives.ReadUInt16BigEndian(b.Slice(p, 2));
    private static int U24(ReadOnlySpan<byte> b, int p) => b[p] << 16 | b[p + 1] << 8 | b[p + 2];
}
