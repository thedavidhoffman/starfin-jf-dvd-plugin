namespace Starfin.Dvd;

/// <summary>A conservative proof of a single authored playback path, independent of MPEG timestamps.</summary>
public sealed record AuthoredTitleTimeline(double DurationSeconds, IReadOnlyDictionary<int, double> CellStarts)
{
    public sealed record Analysis(AuthoredTitleTimeline? Timeline, string Reason);
    private static Analysis Reject(string reason) => new(null, reason);

    public static Analysis AnalyzeTitle(Title title, IReadOnlyList<Title> titles, TitleSet set)
    {
        if (title.TitleSet != set.Number || title.Pgcs.Count != 1 || (title.PlaybackFlags & 0x40) != 0) return Reject("nonlinear-title");
        var chains = set.ProgramChains.Where(p => p.Number == title.Pgcs[0]).ToArray();
        if (chains.Length != 1) return Reject("ambiguous-program-chain");
        var chain = chains[0];
        if (title.Chapters.Count == 0 || title.Chapters[0].StartCell != 1 ||
            title.Chapters.Any(c => c.Pgc != chain.Number || c.StartCell < 1 || c.StartCell > chain.Cells.Count)) return Reject("invalid-chapters");
        bool ExitsTitle(int target)
        {
            var matches = titles.Where(t => t.TitleSet == set.Number && t.TitleWithinSet == target).ToArray();
            return matches.Length == 1 && matches[0].Number != title.Number && matches[0].Pgcs.Count == 1 &&
                matches[0].Pgcs[0] != chain.Number && set.ProgramChains.Count(p => p.Number == matches[0].Pgcs[0]) == 1;
        }
        return Analyze(chain, title.Angles, ExitsTitle);
    }

    public static Analysis Analyze(Pgc chain, int angles, Func<int, bool>? exitsTitle = null)
    {
        if (angles < 1 || angles > 9 || chain.PlaybackMode != 0 || chain.StillSeconds != 0 || chain.Cells.Count == 0 ||
            chain.ProgramStartCells.Count == 0 || chain.ProgramStartCells[0] != 1 ||
            !chain.ProgramStartCells.SequenceEqual(chain.ProgramStartCells.Distinct().Order()) ||
            chain.ProgramStartCells.Any(n => n < 1 || n > chain.Cells.Count)) return Reject("invalid-authored-structure");
        var commands = DvdTimelineCommands.Analyze(chain, exitsTitle);
        if (!commands.Supported) return Reject(commands.Detail);
        bool sawAngles = false;
        var starts = new Dictionary<int, double>();
        double seconds = 0;
        for (int i = 0; i < chain.Cells.Count;)
        {
            var first = chain.Cells[i];
            int count = first.BlockType == 0 ? 1 : angles;
            if (first.BlockType is not (0 or 1) || first.BlockType == 0 && first.BlockMode != 0 ||
                first.BlockType == 1 && (angles < 2 || first.BlockMode != 1) || i + count > chain.Cells.Count) return Reject("invalid-authored-structure");
            sawAngles |= count > 1;
            bool terminal = false;
            for (int a = 0; a < count; a++)
            {
                var cell = chain.Cells[i + a];
                if (cell.Number != i + a + 1 || cell.StillSeconds != 0 || cell.LastSector < cell.FirstSector ||
                    !double.IsFinite(cell.Seconds) || cell.Seconds <= 0 || Math.Abs(cell.Seconds - first.Seconds) > .001 ||
                    count > 1 && (cell.CommandNumber != first.CommandNumber || cell.BlockType != 1 || cell.BlockMode != (a == 0 ? 1 : a == count - 1 ? 3 : 2))) return Reject("invalid-authored-structure");
                starts.Add(cell.Number, seconds);
                terminal |= commands.Cells[cell.Number] == DvdTimelineCommands.CellAction.Tail;
            }
            seconds += first.Seconds;
            if (terminal) return angles > 1 && !sawAngles ? Reject("missing-angle-group") : new(new(Math.Round(seconds, 6), starts), commands.Detail);
            i += count;
        }
        return angles > 1 && !sawAngles ? Reject("missing-angle-group") : new(new(Math.Round(seconds, 6), starts), commands.Detail);
    }

}
