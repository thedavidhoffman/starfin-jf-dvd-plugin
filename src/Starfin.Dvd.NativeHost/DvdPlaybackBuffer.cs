using System.Globalization;

/// <summary>Bounds title production against reported player time, never wall-clock extrapolation.</summary>
sealed class DvdPlaybackBuffer
{
    private readonly object gate = new();
    private readonly Guid playback;
    private readonly string playlist;
    private readonly Action<string> diagnostic;
    private readonly TimeProvider clock;
    private double completed, position;
    private int nextSegment;
    private bool held, paused, stale, started;
    private long lastReport, lastSummary;
    private long? lastSample;

    internal DvdPlaybackBuffer(Guid playback, string directory, Action<string> diagnostic, TimeProvider? clock = null)
    {
        this.playback = playback; playlist = Path.Combine(directory, "index.m3u8"); this.diagnostic = diagnostic;
        this.clock = clock ?? TimeProvider.System;
        lastReport = lastSummary = this.clock.GetTimestamp();
        diagnostic($"reset; playbackId={playback}; lowSeconds=20; highSeconds=30");
    }

    internal void Report(Guid id, double seconds)
    {
        lock (gate)
        {
            // No seeking within a transport unit. Ignore late/backward or impossible reports.
            if (id != playback || !double.IsFinite(seconds) || seconds < position || seconds > completed + 2 || paused && seconds > position) return;
            position = seconds; lastReport = clock.GetTimestamp();
            if (stale) { stale = false; Log("reports-recovered"); }
        }
    }

    internal void SetPaused(bool value) { lock (gate) { paused = value; Log(value ? "player-paused" : "player-resumed"); } }

    internal void Started(Guid id)
    {
        lock (gate)
        {
            if (id != playback || started) return;
            started = true;
            held = false;
            lastReport = clock.GetTimestamp();
            Log("startup-released");
        }
    }

    internal async Task WaitAsync(Action checkPlayback, CancellationToken token)
    {
        while (true)
        {
            token.ThrowIfCancellationRequested();
            checkPlayback(); // Publish startup readiness and observe failures even while input is held.
            if (CanFeed()) return;
            await Task.Delay(100, token);
        }
    }

    internal bool CanFeed()
    {
        lock (gate)
        {
            // Scheduling must not follow system-clock corrections.
            long now = clock.GetTimestamp();
            if (lastSample is not long sampled || clock.GetElapsedTime(sampled, now) >= TimeSpan.FromMilliseconds(100))
            {
                lastSample = now;
                if (File.Exists(playlist))
                {
                    using var file = new FileStream(playlist, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
                    using var reader = new StreamReader(file);
                    string text = reader.ReadToEnd();
                    double? duration = null;
                    foreach (string raw in text.Split('\n'))
                    {
                        string line = raw.Trim();
                        if (line.StartsWith("#EXTINF:", StringComparison.Ordinal))
                            duration = double.Parse(line[8..].TrimEnd(','), CultureInfo.InvariantCulture);
                        else if (duration is double seconds && line.StartsWith("segment-", StringComparison.Ordinal) && line.EndsWith(".ts", StringComparison.Ordinal))
                        {
                            int number = int.Parse(line[8..^3], CultureInfo.InvariantCulture);
                            if (number >= nextSegment)
                            {
                                if (number != nextSegment || !double.IsFinite(seconds) || seconds <= 0)
                                    throw new IOException("DVD buffer cannot establish the completed HLS timeline.");
                                completed += seconds; nextSegment++;
                            }
                            duration = null;
                        }
                    }
                }
            }
            // Startup readiness requires three complete segments. Do not race
            // ahead to the normal buffer target while the client opens HLS.
            // Queued encoder output can overshoot; the plugin also pins the
            // client-visible playlist until the same started acknowledgment.
            if (!started)
            {
                if (!held && nextSegment >= 3) { held = true; Log("startup-held"); }
                return !held;
            }
            if (!paused && !stale && clock.GetElapsedTime(lastReport, now) >= TimeSpan.FromSeconds(30)) { stale = true; Log("reports-stale; retaining-last-target"); }
            double lead = completed - position;
            if (!held && lead >= 30) { held = true; Log("production-held"); }
            else if (held && lead <= 20) { held = false; Log("production-resumed"); }
            if (clock.GetElapsedTime(lastSummary, now) >= TimeSpan.FromSeconds(15)) { lastSummary = now; Log("summary"); }
            return !held;
        }
    }

    private void Log(string state) => diagnostic(FormattableString.Invariant(
        $"{state}; playbackId={playback}; positionSeconds={position:0.000}; completedSeconds={completed:0.000}; leadSeconds={completed - position:0.000}; held={held}; paused={paused}; stale={stale}"));
}
