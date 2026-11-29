using System.Text.Json;
using Starfin.Dvd;

sealed partial class DvdEngine
{
    private readonly Dictionary<(int Domain, int Vts, int Pgc), Pgc?> menuTiming = [];

    private readonly List<(int Vts, uint First, uint Last, double Seconds)> menuPresentationCells = [];

    private void ReadMenuTiming(JsonElement config)
    {
        if (!config.TryGetProperty("menuTiming", out var evidence) || evidence.ValueKind != JsonValueKind.Object) return;
        if (evidence.TryGetProperty("menuAssets", out var assets))
        {
            foreach (var asset in assets.EnumerateArray())
            {
                double seconds = asset.GetProperty("seconds").GetDouble();
                if (double.IsFinite(seconds) && seconds > 0 && seconds <= 600)
                    menuPresentationCells.Add((asset.GetProperty("titleSet").GetInt32(),
                        asset.GetProperty("firstSector").GetUInt32(), asset.GetProperty("lastSector").GetUInt32(), seconds));
            }
        }
        var options = new JsonSerializerOptions(JsonSerializerDefaults.Web);
        void Add(int domain, int vts, JsonElement menus)
        {
            foreach (var language in menus.Deserialize<List<MenuLanguage>>(options) ?? [])
            {
                if (language?.ProgramChains is null) throw new JsonException("Missing menu PGC evidence.");
                foreach (var pgc in language.ProgramChains)
                {
                    if (pgc is null) throw new JsonException("Missing menu PGC evidence.");
                    var key = (domain, vts, pgc.Number);
                    // Without an active-language identity, duplicate PGC numbers are
                    // ambiguous. Missing/ambiguous evidence keeps the authored timer.
                    if (!menuTiming.TryAdd(key, pgc)) menuTiming[key] = null;
                }
            }
        }
        try
        {
            if (evidence.TryGetProperty("videoManagerMenus", out var vmg)) Add(4, 0, vmg);
            if (evidence.TryGetProperty("titleSets", out var sets))
                foreach (var set in sets.EnumerateArray()) Add(8, set.GetProperty("number").GetInt32(), set.GetProperty("menus"));
        }
        catch (Exception e) when (e is JsonException or InvalidOperationException or KeyNotFoundException or FormatException)
        {
            menuTiming.Clear();
            Console.Error.WriteLine("Menu loop command evidence unavailable; retaining authored timing.");
        }
    }

    private bool HasUnconditionalLoopCommands(Point point) =>
        menuTiming.TryGetValue((point.Domain, point.Domain == 4 ? 0 : point.Vts, point.Pgc), out var pgc)
        && pgc is not null && HasUnconditionalLoopCommands(pgc);

    internal static bool HasUnconditionalLoopCommands(Pgc pgc)
    {
        if (pgc.Cells is null || pgc.CellCommands is null || pgc.PostCommands is null || pgc.ProgramStartCells is null) return false;
        // A repeated NAV is not proof of unchanged VM state: a cell command may
        // increment a counter and exit after several laps. Certify only NOP and
        // unconditional LinkPGN/LinkCN within this PGC, with no highlight write.
        // No VM interpreter is duplicated here; every other opcode is unknown.
        bool Safe(string command, bool requireLink = false)
        {
            if (command is null || command.Length != 16) return false;
            byte[] bytes;
            try { bytes = Convert.FromHexString(command); } catch (FormatException) { return false; }
            if (bytes.All(b => b == 0)) return !requireLink;
            if (bytes[0] != 0x20 || bytes[1] is not (6 or 7) || bytes.Skip(2).Take(5).Any(b => b != 0)) return false;
            int target = bytes[7];
            return target > 0 && (bytes[1] == 6
                ? target <= 127 && target <= pgc.ProgramStartCells.Count && pgc.Cells.Any(c => c.Number == pgc.ProgramStartCells[target - 1])
                : pgc.Cells.Any(c => c.Number == target));
        }
        // Require an explicit terminal link, preventing implicit Next-PGC/reentry
        // from executing precommands even when the observed PGC number is unchanged.
        return pgc.Cells.Count > 0 && pgc.PlaybackMode == 0 && pgc.StillSeconds == 0 &&
            pgc.Cells.All(c => c.StillSeconds == 0 && c.CommandNumber >= 0 && c.CommandNumber <= pgc.CellCommands.Count) &&
            pgc.CellCommands.All(c => Safe(c)) && pgc.PostCommands.Count > 0 &&
            pgc.PostCommands.All(c => Safe(c)) && Safe(pgc.PostCommands[^1], requireLink: true);
    }
}
