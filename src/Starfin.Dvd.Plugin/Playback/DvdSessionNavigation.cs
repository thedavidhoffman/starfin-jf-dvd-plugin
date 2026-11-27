namespace Starfin.Dvd.Plugin.Playback;

public sealed partial class DvdSessionManager
{
    // Only button activation waits for navigation classification. The command
    // gate preserves replay ordering; Sync must remain free for native events.
    private async Task<object> ActivateButtonAsync(Session s, string owner, string discId, Guid id, DvdSessionCommand command)
    {
        TaskCompletionSource completion;
        lock (s.Sync)
        {
            var response = Command(owner, discId, id, command);
            if (s.State != "starting" || s.ResourcesReleased) return response;
            completion = new(TaskCreationOptions.RunContinuationsAsynchronously);
            s.NavigationCompletion = (s.NativeGeneration, completion);
        }
        try
        {
            try { await completion.Task.WaitAsync(TimeSpan.FromMilliseconds(500)); }
            catch (TimeoutException) { } // The normal status poll delivers late outcomes.
            lock (s.Sync)
            {
                if (s.ResourcesReleased && s.State is not ("failed" or "stopped"))
                    throw Error(410, "session-ended", "Open a new DVD session.");
                return Snapshot(s);
            }
        }
        finally
        {
            lock (s.Sync)
                if (s.NavigationCompletion?.Completion == completion) s.NavigationCompletion = null;
        }
    }
}
