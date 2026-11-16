using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;

namespace Starfin.Dvd;

/// <summary>Compiles a bounded graph of menu register states into existing client actions.
/// Unknown commands/registers fail closed. This is not a playback-time DVD VM.</summary>
internal sealed class MenuCommandExplorer(DiscManifest disc, CancellationToken token)
{
    private sealed record Location(int Vts, string Language, Pgc Pgc);
    private sealed class State
    {
        public int?[] General = new int?[16];
        public int?[] System = new int?[24];
        public State Copy() => new() { General = (int?[])General.Clone(), System = (int?[])System.Clone() };
        // Incoming focus belongs to the navigation edge. Every button activation
        // overwrites SPRM 8 before reading commands, so it cannot distinguish screens.
        public string Key => string.Join(',', General.Concat(System.Where((_, i) => i != 8)).Select(v => v?.ToString() ?? "?"));
        public int? Read(int code) => (code & 128) != 0 ? (code & 31) < System.Length ? System[code & 31] : null : General[code & 15];
    }
    private sealed class Unresolved(string reason) : Exception(reason);
    private readonly List<Location> _locations = disc.VideoManagerMenus.SelectMany(l => l.ProgramChains.Select(p => new Location(0, l.Language, p)))
        .Concat(disc.TitleSets.SelectMany(t => t.Menus.SelectMany(l => l.ProgramChains.Select(p => new Location(t.Number, l.Language, p))))).ToList();
    private readonly JsonObject _screens = new();
    private readonly (int Audio, int SubtitleAngle) _deferredStreamRegisters = DeferredStreamRegisters.Find(disc);
    private readonly Queue<(string Key, Location Location, int Cell, State State, MenuAsset Asset)> _pending = new();
    private readonly List<(string Key, Location Location, int Cell, State State, MenuAsset Asset)> _staged = [];
    private int _steps;
    public string? EntryFailure { get; private set; }
    private const int MaxScreens = 256;
    private void Step()
    {
        token.ThrowIfCancellationRequested();
        if (++_steps > 512) throw new Unresolved("Command path exceeds 512 steps or contains a cycle.");
    }
    private static JsonObject Unsupported(string reason) => new() { ["action"] = "unsupported", ["reason"] = reason };
    private JsonObject Attempt(Func<JsonObject> work)
    {
        _steps = 0;
        _staged.Clear();
        JsonObject result;
        try { result = work(); }
        catch (Unresolved e) { result = Unsupported(e.Message); }
        if (result["action"]!.GetValue<string>() == "unsupported")
            foreach (var item in _staged) _screens.Remove(item.Key);
        else
            foreach (var item in _staged) _pending.Enqueue(item);
        return result;
    }
    public NavigationResult? Build()
    {
        var entries = _locations.Where(l => l.Vts == 0 && l.Pgc.EntryMenu == "title").ToArray();
        if (entries.Length != 1) { EntryFailure = "A unique title-menu entry could not be identified."; return null; }
        var start = new State();
        Array.Fill(start.General, 0);
        // Explicit menu-session defaults; player-dependent registers remain unknown.
        string language = entries[0].Language;
        if (language.Length == 2) start.System[0] = start.System[16] = start.System[18] = (language[0] << 8) | language[1];
        start.System[1] = 0; start.System[2] = 0; start.System[3] = 1; start.System[8] = 1024;
        // Preserve unconditional first-play register initialization, then request the title menu.
        // Startup title playback/region checks are not simulated as menu navigation.
        foreach (string hex in disc.FirstPlay?.PreCommands ?? [])
        {
            var b = Convert.FromHexString(hex);
            if (b.Length != 8 || b[0] != 0x71 || b[1] != 0 || b[2] != 0 || b[3] > 15 || b[6] != 0 || b[7] != 0) break;
            start.General[b[3]] = b[4] * 256 + b[5];
        }
        var home = Attempt(() => Enter(entries[0], start));
        if (home["action"]!.GetValue<string>() != "navigate")
        {
            EntryFailure = home["reason"]?.GetValue<string>() ?? "Title-menu entry leads to content instead of a menu.";
            return null;
        }
        string initial = home["screen"]!.GetValue<string>();
        while (_pending.TryDequeue(out var item))
        {
            token.ThrowIfCancellationRequested();
            var buttons = _screens[item.Key]!["buttons"]!.AsObject();
            foreach (var button in item.Asset.Navigation[0].Buttons.Where(b => b.Group == 1))
            {
                var next = item.State.Copy();
                next.System[8] = button.Number * 1024;
                var action = Attempt(() =>
                {
                    var result = Commands([button.CommandHex], item.Location, item.Cell, next)
                        ?? Screen(item.Location, item.Cell, next);
                    if (next.System[2] != item.State.System[2] || next.System[3] != item.State.System[3])
                        return Unsupported("Subtitle/angle selection is not supported by playback.");
                    int changed = Enumerable.Range(0, 16).Where(i => next.General[i] != item.State.General[i]).Aggregate(0, (mask, i) => mask | (1 << i));
                    if ((changed & _deferredStreamRegisters.SubtitleAngle) != 0
                        || (changed & _deferredStreamRegisters.Audio) != 0 && next.System[1] == item.State.System[1])
                        return Unsupported("Deferred title-entry audio/subtitle settings require playback VM state support.");
                    if (next.System[1] != item.State.System[1])
                    {
                        if (result["action"]!.GetValue<string>() != "navigate" || next.System[1] is not int audio
                            || !disc.TitleSets.Any(t => t.Number == item.Location.Vts && t.Audio.Any(a => a.Number == audio + 1)))
                            return Unsupported("Audio change has no supported menu destination/track.");
                        result["action"] = "audio"; result["track"] = audio + 1;
                    }
                    return result;
                });
                action["label"] = $"Button {button.Number}";
                action["commandHex"] = button.CommandHex;
                if (button.AutoAction) action["hidden"] = true;
                buttons[button.Number.ToString()] = action;
            }
        }
        int explored = _screens.Count;
        var reduced = MenuStateReducer.Reduce(_screens, initial, token);
        var issues = new List<string>
        {
            $"Explored {explored} register states; emitted {reduced.Screens.Count} behaviorally distinct menu screens.",
            "Menu-session defaults: menu language, audio 1, subtitles off, angle 1. Startup titles are skipped; resume, timers and playback-time state changes are not simulated.",
            "Noninteractive transition cells are traversed without playing their video. Labels remain generic button numbers."
        };
        foreach (int number in reduced.Screens.SelectMany(s => s.Value!["buttons"]!.AsObject().Select(b => b.Value!))
            .Where(b => b["action"]!.GetValue<string>() == "select").Select(b => b["title"]!.GetValue<int>()).Distinct().Order())
        {
            var title = disc.Titles.Single(t => t.Number == number);
            var set = disc.TitleSets.Single(t => t.Number == title.TitleSet);
            if (set.ProgramChains.Any(p => title.Pgcs.Contains(p.Number) && p.PostCommands.Any(c => c != "0000000000000000")))
                issues.Add($"Title {number} has post-playback DVD commands. Selection starts this title only; automatic continuation is not implemented.");
        }
        return MenuNavigationBuilder.Result(new JsonObject
        {
            ["ifoSha256"] = disc.IfoSha256, ["provenance"] = "Bounded menu register-state exploration; title-menu entry with explicit defaults.",
            ["aliases"] = new JsonObject(), ["screens"] = reduced.Screens
        }, reduced.InitialScreen, issues);
    }
    private Location Find(Location from, int pgc, int? vts = null) => _locations.SingleOrDefault(l => l.Vts == (vts ?? from.Vts) && l.Language == from.Language && l.Pgc.Number == pgc)
        ?? throw new Unresolved("Menu target is absent in the current language/domain.");
    private JsonObject Enter(Location loc, State state)
    {
        Step();
        return Commands(loc.Pgc.PreCommands, loc, 1, state) ?? Screen(loc, 1, state);
    }
    private JsonObject Post(Location loc, int cell, State state)
    {
        Step();
        return Commands(loc.Pgc.PostCommands, loc, cell, state)
            ?? (loc.Pgc.Next > 0 ? Enter(Find(loc, loc.Pgc.Next), state) : throw new Unresolved("Menu has no actionable continuation."));
    }
    private JsonObject Screen(Location loc, int cellNumber, State state)
    {
        Step();
        if (cellNumber > loc.Pgc.Cells.Count) return Post(loc, cellNumber, state);
        if (cellNumber < 1) throw new Unresolved("Invalid menu cell.");
        var cell = loc.Pgc.Cells[cellNumber - 1];
        if (cell.BlockType != 0 || cell.BlockMode != 0) throw new Unresolved("Interleaved menu cells are not supported.");
        var asset = disc.MenuAssets.SingleOrDefault(a => a.TitleSet == loc.Vts && a.FirstSector == cell.FirstSector && a.LastSector == cell.LastSector);
        if (asset is null) throw new Unresolved("Menu cell has no extracted asset.");
        if (asset.Navigation.Count == 0)
        {
            if (cell.StillSeconds == 255) throw new Unresolved("Noninteractive cell waits indefinitely.");
            JsonObject? linked = null;
            if (cell.CommandNumber > 0)
            {
                if (cell.CommandNumber > loc.Pgc.CellCommands.Count) throw new Unresolved("Missing cell command.");
                linked = Commands([loc.Pgc.CellCommands[cell.CommandNumber - 1]], loc, cellNumber, state);
            }
            return linked ?? Screen(loc, cellNumber + 1, state);
        }
        if (asset.Image is null || asset.Navigation.Count != 1) throw new Unresolved("Menu image is missing or highlight actions change over time.");
        string identity = $"{loc.Vts}/{loc.Language}/{loc.Pgc.Number}/{cellNumber}/{state.Key}";
        string key = $"vts{loc.Vts:D2}-{loc.Language}-pgc{loc.Pgc.Number}-c{cellNumber}-" + Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(identity)))[..16].ToLowerInvariant();
        if (!_screens.ContainsKey(key))
        {
            if (_screens.Count >= MaxScreens) throw new Unresolved("Menu state graph exceeds 256 screens.");
            _screens[key] = new JsonObject { ["assetId"] = asset.Id, ["name"] = $"Menu {loc.Pgc.Number}, page {cellNumber}",
                ["section"] = "menu", ["buttonGroup"] = 1, ["buttons"] = new JsonObject() };
            _staged.Add((key, loc, cellNumber, state.Copy(), asset));
        }
        var action = new JsonObject { ["action"] = "navigate", ["screen"] = key };
        int focus = (state.System[8] ?? 0) / 1024;
        if (asset.Navigation[0].Buttons.Any(b => b.Group == 1 && b.Number == focus)) action["focusButton"] = focus;
        return action;
    }
    private JsonObject Title(Location loc, int number, int chapter, bool global)
    {
        var title = disc.Titles.SingleOrDefault(t => global ? t.Number == number : t.TitleSet == loc.Vts && t.TitleWithinSet == number);
        if (title is null || title.Angles > 1 || title.LinearDurationSeconds is null || !title.Chapters.Any(c => c.Number == chapter))
            throw new Unresolved("Title/chapter is absent, nonlinear or multi-angle.");
        return new JsonObject { ["action"] = "select", ["title"] = title.Number, ["chapter"] = chapter };
    }
    private JsonObject? Commands(IReadOnlyList<string> commands, Location loc, int cell, State state)
    {
        for (int line = 0; line < commands.Count; line++)
        {
            Step();
            byte[] b = Convert.FromHexString(commands[line]);
            if (b.Length != 8) throw new Unresolved("Invalid DVD command length.");
            int Word(int i) => b[i] * 256 + b[i + 1];
            int? Operand(int i, bool immediate) => immediate ? Word(i) : state.Read(b[i + 1]);
            int type = b[0] >> 5, op = b[1] & 15, compare = (b[1] >> 4) & 7;
            bool immediate = (b[0] & 16) != 0;
            if (type > 3) throw new Unresolved("Combined DVD arithmetic/link class is not supported: " + commands[line]);
            if (compare != 0)
            {
                int? left, right;
                if (type == 2 || (type == 1 && immediate)) { left = state.Read(b[6]); right = state.Read(b[7]); }
                else if (type == 3) { left = state.Read(b[2]); right = Operand(6, (b[1] & 128) != 0); }
                else { left = state.Read(b[3]); right = Operand(4, (b[1] & 128) != 0); }
                if (left is null || right is null) throw new Unresolved("DVD branch depends on an unknown player register.");
                bool match = compare switch { 1 => (left & right) != 0, 2 => left == right, 3 => left != right, 4 => left >= right, 5 => left > right, 6 => left <= right, 7 => left < right, _ => false };
                if (!match) continue;
            }
            if (type == 0)
            {
                if (op == 0) continue;
                if (op == 2) return null;
                if (op != 1 || b[7] < 1 || b[7] > commands.Count) throw new Unresolved("Unsupported special command or invalid goto.");
                line = b[7] - 2; continue;
            }
            if (type == 3)
            {
                int reg = b[3] & 15;
                int? value = Operand(4, immediate);
                state.General[reg] = (b[0] & 15) switch
                {
                    1 => value,
                    3 => state.General[reg] is int old && value is int add ? Math.Min(65535, old + add) : null,
                    9 => state.General[reg] & value,
                    10 => state.General[reg] | value,
                    _ => throw new Unresolved("Unsupported register arithmetic.")
                };
            }
            if (type == 2)
            {
                int set = b[0] & 15;
                if (set == 6) state.System[8] = Operand(4, immediate);
                else if (set == 1)
                {
                    // SetSTN can be part of menu initialization, including temporary
                    // assignments. Evaluate the sequence before exposing its net effect.
                    for (int stream = 1; stream <= 3; stream++)
                        if ((b[stream + 2] & 128) != 0)
                            state.System[stream] = immediate ? b[stream + 2] & 127 : state.General[b[stream + 2] & 15];
                }
                else throw new Unresolved("Unsupported system register command.");
            }
            if (type == 1 && immediate)
            {
                if (op is 2 or 3 or 5) return Title(loc, b[5] & 127, op == 5 ? Word(2) & 1023 : 1, op == 2);
                if (op == 6 && (b[5] >> 6) == 3) return Enter(Find(loc, Word(2) & 32767, 0), state);
                if (op == 6 && (b[5] >> 6) == 2)
                {
                    var target = _locations.SingleOrDefault(l => l.Vts == b[4] && l.Language == loc.Language && (l.Pgc.EntryId & 15) == (b[5] & 15));
                    return target is null ? throw new Unresolved("VTS menu entry is absent.") : Enter(target, state);
                }
                throw new Unresolved("Unsupported DVD jump/call.");
            }
            if (op == 0) continue;
            if (op == 4) return Enter(Find(loc, Word(6) & 32767), state);
            int focus = (Word(6) >> 10) & 63;
            if (focus > 0) state.System[8] = focus * 1024;
            if (op == 6)
            {
                int program = b[7] & 127;
                if (program < 1 || program > loc.Pgc.ProgramStartCells.Count) throw new Unresolved("Invalid menu program.");
                return Screen(loc, loc.Pgc.ProgramStartCells[program - 1], state);
            }
            if (op == 7) return Screen(loc, b[7], state);
            if (op == 1)
            {
                int program = loc.Pgc.ProgramStartCells.FindLastIndex(c => c <= cell);
                int sub = b[7] & 31;
                if (sub == 13) return Post(loc, cell, state);
                if (sub is 5 or 6 or 7)
                {
                    program += sub == 6 ? 1 : sub == 7 ? -1 : 0;
                    if (program < 0 || program >= loc.Pgc.ProgramStartCells.Count) throw new Unresolved("Menu program link is out of bounds.");
                    return Screen(loc, loc.Pgc.ProgramStartCells[program], state);
                }
                if (sub is 1 or 2 or 3) return Screen(loc, cell + (sub == 2 ? 1 : sub == 3 ? -1 : 0), state);
                throw new Unresolved("Resume or unsupported relative DVD link.");
            }
            throw new Unresolved("Unsupported DVD link.");
        }
        return null;
    }
}
