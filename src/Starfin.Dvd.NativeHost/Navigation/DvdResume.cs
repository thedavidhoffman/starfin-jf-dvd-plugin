using System.Runtime.InteropServices;
using System.Text.Json;

/// <summary>Pointer-free VM checkpoints and a bounded index in playback presentation time.</summary>
sealed partial class DvdEngine
{
    private bool checkpointEnabled;
    private PlaybackMeasurements<ResumeBundle>? outputCheckpoints;
    private long checkpointInputBytes;
    private nint restoredMenuOwner;
    private byte[]? savedMenuBytes;
    private byte[]? checkpointDiscId;
    private ResumeBundle? restoreBundle;
    private readonly object checkpointGate = new();
    private string checkpointReason = "not-ready";
    private sealed record ResumeBundle(int Version, byte[] Native, byte[]? Menu, int TitleNumber, double PgcPositionSeconds);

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
                do { point = Read(); } while (point.Event != DvdNavigationEvent.NavPacket);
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

    private void BeginCheckpointTimeline()
    {
        lock (checkpointGate) { outputCheckpoints = null; checkpointInputBytes = 0; checkpointReason = "not-title-playback"; }
    }

    private void IndexCheckpoint(Point point)
    {
        if (point.Event != DvdNavigationEvent.NavPacket) return;
        outputCheckpoints?.AddNavigation(checkpointInputBytes, point.NavStart, point.NavEnd, point.PgcTime);
        if (point.Checkpoint is not null)
            outputCheckpoints?.Add(checkpointInputBytes, new(1, point.Checkpoint, savedMenuBytes, point.Title, point.PgcTime));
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
            var selected = outputCheckpoints?.Select(expected, seconds);
            checkpointReason = selected is null ? outputCheckpoints?.Reason ?? "not-title-playback" : "ready";
            return selected;
        }
    }
}
