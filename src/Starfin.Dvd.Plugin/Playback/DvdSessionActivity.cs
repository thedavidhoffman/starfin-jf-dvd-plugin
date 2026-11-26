namespace Starfin.Dvd.Plugin.Playback;

public sealed record DvdSessionActivity(Guid SessionId, Guid UserId, DvdClientIdentity Client,
    string DiscId, string DiscName, int? TitleNumber, string State, string SelectedFilterId,
    string? AppliedFilterId, DateTimeOffset LastActivityUtc)
{
    public string? UserName { get; init; }
}

public sealed partial class DvdSessionManager
{
    /// <summary>Read-only administration snapshot. Never renews a session's lease.</summary>
    public DvdSessionActivity[] ActiveSessions()
    {
        var result = new List<DvdSessionActivity>();
        foreach (var session in sessions.Values)
        {
            lock (session.Sync)
            {
                var activity = Activity(session);
                if (activity is not null) result.Add(activity);
            }
        }
        return result.OrderBy(s => s.SessionId).ToArray();
    }

    private static DvdSessionActivity? Activity(Session s)
    {
        if (s.ResourcesReleased || s.State is "stopped" or "failed") return null;
        var state = s.State switch
        {
            "starting" or "preparingPlayback" => "preparing",
            "playing" or "awaitingCompletion" when s.Paused => "paused",
            "playing" or "awaitingCompletion" when s.Playback is null || s.ClientStartedPlayback != s.Playback => "preparing",
            "playing" or "awaitingCompletion" => "playing",
            _ => s.State
        };
        return new(s.Id, s.UserId, s.Client, s.DiscId, s.Disc?.Name ?? "Unknown disc",
            s.TitleIdentity?.titleNumber, state,
            s.SelectedFilter, s.AppliedFilter, s.LastAccess);
    }
}
