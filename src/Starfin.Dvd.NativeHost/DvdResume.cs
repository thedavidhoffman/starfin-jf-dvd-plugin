using System.Runtime.InteropServices;
using System.Text.Json;

/// <summary>Pointer-free VM checkpoints and a bounded index in playback presentation time.</summary>
sealed partial class DvdEngine
{
    private bool checkpointEnabled;
    private nint restoredMenuOwner;
    private byte[]? savedMenuBytes;
    private byte[]? checkpointDiscId;
    private ResumeBundle? restoreBundle;
    private readonly object checkpointGate = new();
    private readonly List<TimedCheckpoint> checkpoints = [];
    private Guid checkpointPlayback;
    private uint? sourceOrigin, previousNav;
    private bool mappingValid;
    private bool originConfirmed;
    private string checkpointReason = "not-ready";
    private readonly HashSet<int> initialStreams = [];
    private const double CheckpointWindowSeconds = 300;
    private sealed record ResumeBundle(int Version, byte[] Native, byte[]? Menu, int TitleNumber, double PgcPositionSeconds);
    private sealed record TimedCheckpoint(double Position, ResumeBundle Bundle);

    private void ConfigureResume(JsonElement config)
    {
        // Old isolated tools may use an upstream library without our extension.
        // A production resume-capable session explicitly requires the matching ABI.
        checkpointEnabled = config.TryGetProperty("checkpointEnabled", out var enabled) && enabled.GetBoolean();
        if (!checkpointEnabled) return;
        if (Native.starfin_checkpoint_version() != 1) throw new IOException("Native DVD checkpoint ABI is incompatible.");
        if (config.TryGetProperty("resume", out var resume) && resume.ValueKind == JsonValueKind.Object)
        {
            restoreBundle = resume.Deserialize<ResumeBundle>() ?? throw new IOException("Invalid DVD resume checkpoint.");
            if (restoreBundle.Version != 1) throw new IOException("Incompatible DVD resume checkpoint.");
        }
    }

    private byte[]? CaptureCheckpoint()
    {
        if (!checkpointEnabled) return null;
        if (checkpointDiscId is null)
        {
            var id = new byte[16];
            if (Native.starfin_checkpoint_disc_id(handle, id) != 1) return null;
            checkpointDiscId = id;
        }
        var bytes = new byte[480];
        return Native.starfin_checkpoint_save(handle, bytes, bytes.Length, checkpointDiscId) == bytes.Length ? bytes : null;
    }

    private void RestoreCheckpoint()
    {
        if (restoreBundle is not { } bundle) return;
        if (bundle.Menu is { } menu)
        {
            var callbacks = new Native.LogCallbacks { Log = Marshal.GetFunctionPointerForDelegate(logger) };
            Check(Native.dvdnav_open2(out restoredMenuOwner, 0, ref callbacks, iso));
            if (Native.starfin_checkpoint_restore(restoredMenuOwner, menu, menu.Length) != 1) throw new IOException("Saved DVD menu is incompatible with this disc.");
            nint content = handle;
            try
            {
                handle = restoredMenuOwner;
                Point point;
                do { point = Read(); } while (point.Event != 7);
                CaptureMenu(point);
            }
            finally { handle = content; vts = domain = cell = 0; subpicturePalette = null; }
        }
        if (Native.starfin_checkpoint_restore(handle, bundle.Native, bundle.Native.Length) != 1)
            throw new IOException("Saved DVD playback is incompatible with this disc.");
        Console.Error.WriteLine(FormattableString.Invariant($"DVD bookmark resume: restored; DVD title={bundle.TitleNumber}; program-chain positionSeconds={bundle.PgcPositionSeconds}"));
        opening = false;
        restoreBundle = null;
    }

    private void BeginCheckpointTimeline(Point first)
    {
        lock (checkpointGate)
        {
            checkpoints.Clear(); checkpointPlayback = playback;
            sourceOrigin = previousNav = null;
            initialStreams.Clear(); originConfirmed = false;
            mappingValid = checkpointEnabled && first.Domain == 2;
            checkpointReason = mappingValid ? "timestamps-pending" : "not-title-playback";
        }
    }

    private void IndexCheckpoint(Point point)
    {
        if (point.Event != 7 || !mappingValid) return;
        lock (checkpointGate)
        {
            // A discontinuity cannot be converted by guessing title elapsed time:
            // FFmpeg may repair it. Keep playback, but refuse ambiguous bookmarks.
            if (previousNav is uint prior && (unchecked((int)(point.NavStart - prior)) < 0 || unchecked((int)(point.NavStart - prior)) > 180000))
            { mappingValid = false; checkpointReason = "timestamp-discontinuity"; checkpoints.Clear(); return; }
            previousNav = point.NavStart;
            sourceOrigin ??= point.NavStart;
            double seconds = unchecked((int)(point.NavStart - sourceOrigin.Value)) / 90000d;
            if (point.Checkpoint is null || seconds < 0) return;
            checkpoints.Add(new(seconds, new(1, point.Checkpoint, savedMenuBytes, point.Title, point.PgcTime)));
            checkpoints.RemoveAll(c => c.Position < seconds - CheckpointWindowSeconds);
        }
    }

    private void ObserveInputTimestamps(Point point)
    {
        if (!mappingValid || sourceOrigin is not uint origin || point.Event is not (0 or 7)) return;
        var data = point.Data.AsSpan(0, point.Length);
        lock (checkpointGate)
        {
            // DVD sectors contain an MPEG-2 pack followed by length-delimited
            // packets. Never search inside their compressed payload: an ordinary
            // video byte pattern can resemble a PES audio header (observed on
            // The Visitation), falsely invalidate timestamps and freeze resume.
            if (data.Length < 14 || data[0] != 0 || data[1] != 0 || data[2] != 1 || data[3] != 0xba || (data[4] & 0xc0) != 0x40)
            { RejectTimestampPacket(); return; }
            int next = 14 + (data[13] & 7);
            if (next > data.Length) { RejectTimestampPacket(); return; }
            while (next < data.Length)
            {
                int i = next;
                if (i + 4 > data.Length || data[i] != 0 || data[i + 1] != 0 || data[i + 2] != 1)
                { RejectTimestampPacket(); return; }
                int stream = data[i + 3];
                if (stream == 0xb9) return; // Program end, with no length field.
                if (stream < 0xbb || i + 6 > data.Length) { RejectTimestampPacket(); return; }
                int length = (data[i + 4] << 8) | data[i + 5];
                next = i + 6 + length;
                // DVD PES packets are bounded by the sector. An unbounded or
                // truncated packet cannot safely establish a resume time origin.
                if (length == 0 || next > data.Length) { RejectTimestampPacket(); return; }
                if (stream != 0xbd && stream is not (>= 0xc0 and <= 0xef)) continue;
                if (length < 3 || (data[i + 6] & 0xc0) != 0x80 || i + 9 + data[i + 8] > next)
                { RejectTimestampPacket(); return; }
                int flags = data[i + 7] >> 6;
                if (flags == 0) continue; // This packet carries no timestamp.
                if (flags == 1 || data[i + 8] < (flags == 3 ? 10 : 5) ||
                    (data[i + 9] >> 4) != flags || (data[i + 9] & 1) == 0 ||
                    (data[i + 11] & 1) == 0 || (data[i + 13] & 1) == 0)
                { RejectTimestampPacket(); return; }
                if (stream == 0xbd)
                {
                    int payload = i + 9 + data[i + 8];
                    if (payload >= next || data[payload] is not (>= 0x80 and <= 0xaf)) continue;
                    stream = 0x100 + data[payload];
                }
                if (!initialStreams.Add(stream)) continue;
                long pts = ((long)(data[i + 9] & 14) << 29) | ((long)data[i + 10] << 22) |
                    ((long)(data[i + 11] & 254) << 14) | ((long)data[i + 12] << 7) | (long)((uint)(data[i + 13] & 254) >> 1);
                double delta = unchecked((int)((uint)pts - origin)) / 90000d;
                // FFmpeg rebases against initial PES timestamps, which can precede
                // the NAV's presentation timestamp (audio lead). Our conservative
                // rewind is safe only within this explicitly checked tolerance.
                if (Math.Abs(delta) > .5) { mappingValid = false; checkpointReason = $"initial-timestamp-offset:{delta:F3}"; checkpoints.Clear(); return; }
                if (stream is >= 0xe0 and <= 0xef) { originConfirmed = true; checkpointReason = "ready"; }
            }
        }
    }

    private void RejectTimestampPacket()
    {
        // Keep playing malformed input if FFmpeg can handle it, but never guess
        // a bookmark position or resynchronize by scanning through its payload.
        mappingValid = false; checkpointReason = "invalid-mpeg-packet"; checkpoints.Clear();
    }

    private void SaveProgress(JsonElement command)
    {
        Guid request = command.GetProperty("requestId").GetGuid();
        Guid expected = command.GetProperty("playbackId").GetGuid();
        double seconds = command.GetProperty("positionSeconds").GetDouble();
        ResumeBundle? bundle = SelectBookmark(expected, seconds);
        Emit(new { signal = "checkpoint", requestId = request, playbackId = expected, checkpoint = bundle, reason = bundle is null ? checkpointReason : null });
    }

    private ResumeBundle? SelectBookmark(Guid expected, double seconds)
    {
        lock (checkpointGate)
        {
            // Conservative two-second replay allowance absorbs frame-boundary
            // alignment; never substitute the encoder's read-ahead position.
            double target = Math.Max(0, seconds - 1);
            if (mappingValid && originConfirmed && expected == checkpointPlayback && double.IsFinite(seconds) && seconds >= 0)
            {
                var candidate = checkpoints.LastOrDefault(c => c.Position <= target);
                if (candidate is not null && seconds - candidate.Position <= 2.5) return candidate.Bundle;
            }
            return null;
        }
    }
}
