using System.Text.Json.Nodes;

namespace Starfin.Dvd;

public sealed record NavigationResult(string Profile, string Status, string? InitialScreen, JsonObject MenuMap,
    int SupportedButtons, int UnsupportedButtons, IReadOnlyList<string> Issues);

/// <summary>Reviewed fingerprints plus deliberately bounded static resolution, not a DVD VM.</summary>
public static class MenuNavigationBuilder
{
    public const string Profile = "starfin-menu-actions/2";
    private sealed record Context(int Vts, string Language, Pgc Pgc)
    {
        public string Key => $"vts{Vts:D2}-{Language}-pgc{Pgc.Number}";
    }

    public static NavigationResult Build(DiscManifest disc, CancellationToken token = default, bool useReviewedProfiles = true)
    {
        if (useReviewedProfiles)
        {
            var assembly = typeof(MenuNavigationBuilder).Assembly;
            foreach (string name in assembly.GetManifestResourceNames().Where(n => n.EndsWith(".menu-map.json", StringComparison.Ordinal)))
            {
                token.ThrowIfCancellationRequested();
                using var stream = assembly.GetManifestResourceStream(name)!;
                var map = JsonNode.Parse(stream)!.AsObject();
                if (map["ifoSha256"]!.GetValue<string>() != disc.IfoSha256) continue;
                ValidateReviewed(disc, map);
                return Result(map, "home", true, []);
            }
        }
        var basic = BuildStatic(disc, token);
        if (basic.InitialScreen is not null) return basic;
        return new MenuCommandExplorer(disc, token).Build() ?? basic;
    }

    private static void ValidateReviewed(DiscManifest disc, JsonObject map)
    {
        var screens = map["screens"]!.AsObject();
        var aliases = map["aliases"]!.AsObject();
        bool Target(string key) => screens.ContainsKey(key) || aliases.ContainsKey(key);
        foreach (var alias in aliases)
            foreach (var target in alias.Value!.AsArray())
                if (!screens.ContainsKey(target!.GetValue<string>())) throw new InvalidDataException("Reviewed alias has no target screen.");
        foreach (var pair in screens)
        {
            var screen = pair.Value!;
            var asset = disc.MenuAssets.SingleOrDefault(x => x.Id == screen["assetId"]!.GetValue<string>());
            if (asset?.Image is null) throw new InvalidDataException($"Reviewed screen {pair.Key} is missing its extracted image.");
            int group = screen["buttonGroup"]?.GetValue<int>() ?? 1;
            var buttons = asset.Navigation.FirstOrDefault()?.Buttons.Where(x => x.Group == group).Select(x => x.Number).ToHashSet() ?? [];
            if (!buttons.SetEquals(screen["buttons"]!.AsObject().Select(x => int.Parse(x.Key))))
                throw new InvalidDataException($"Reviewed screen {pair.Key} no longer matches the extracted buttons.");
            foreach (var entry in screen["buttons"]!.AsObject())
            {
                var action = entry.Value!;
                string kind = action["action"]!.GetValue<string>();
                if (action["screen"] is JsonNode target && !Target(target.GetValue<string>()))
                    throw new InvalidDataException("Reviewed action has no target screen.");
                if (kind == "select")
                {
                    var title = disc.Titles.SingleOrDefault(t => t.Number == action["title"]!.GetValue<int>());
                    if (title is null || !title.Chapters.Any(c => c.Number == action["chapter"]!.GetValue<int>()))
                        throw new InvalidDataException("Reviewed action has no matching DVD title/chapter.");
                }
                if (kind == "audio" && !disc.TitleSets.Any(t => t.Number == asset.TitleSet && t.Audio.Any(a => a.Number == action["track"]!.GetValue<int>())))
                    throw new InvalidDataException("Reviewed audio action has no matching DVD track.");
            }
        }
        if (!screens.ContainsKey("home")) throw new InvalidDataException("Reviewed home screen is missing.");
    }

    private static NavigationResult BuildStatic(DiscManifest disc, CancellationToken token)
    {
        var contexts = disc.VideoManagerMenus.SelectMany(l => l.ProgramChains.Select(p => new Context(0, l.Language, p)))
            .Concat(disc.TitleSets.SelectMany(t => t.Menus.SelectMany(l => l.ProgramChains.Select(p => new Context(t.Number, l.Language, p))))).ToList();
        var screens = new JsonObject();
        var assets = new Dictionary<string, MenuAsset>();
        var issues = new List<string>();
        foreach (var context in contexts)
        {
            token.ThrowIfCancellationRequested();
            // Multiple-cell menus and highlight changes need temporal/VM interpretation, not an arbitrary first cell.
            if (context.Pgc.Cells.Count != 1) continue;
            var cell = context.Pgc.Cells[0];
            var asset = disc.MenuAssets.SingleOrDefault(a => a.TitleSet == context.Vts && a.FirstSector == cell.FirstSector && a.LastSector == cell.LastSector);
            if (asset?.Image is null || asset.Navigation.Count == 0) continue;
            assets[context.Key] = asset;
            screens[context.Key] = new JsonObject { ["assetId"] = asset.Id, ["name"] = $"Menu {context.Pgc.Number} ({context.Language}, VTS {context.Vts})",
                ["section"] = "menu", ["buttonGroup"] = 1, ["buttons"] = new JsonObject() };
        }
        JsonObject Unsupported(string reason) => new() { ["action"] = "unsupported", ["reason"] = reason };
        JsonObject Title(int number, int chapter)
        {
            var title = disc.Titles.SingleOrDefault(t => t.Number == number);
            if (title is null || title.Angles > 1 || title.LinearDurationSeconds is null || !title.Chapters.Any(c => c.Number == chapter))
                return Unsupported("Title/chapter is missing, multi-angle or non-linear.");
            return new() { ["action"] = "select", ["title"] = number, ["chapter"] = chapter };
        }
        JsonObject Menu(Context target, HashSet<string> visited)
        {
            if (visited.Count >= 32 || !visited.Add(target.Key)) return Unsupported("Menu command chain is cyclic or exceeds the static limit.");
            var pre = target.Pgc.PreCommands.Where(c => c != "0000000000000000").ToArray();
            if (pre.Length > 0)
                return pre.Length == 1 ? Decode(pre[0], target, visited) : Unsupported("Menu entry depends on multiple DVD VM commands.");
            if (screens.ContainsKey(target.Key)) return new() { ["action"] = "navigate", ["screen"] = target.Key };
            if (target.Pgc.Cells.Count == 0)
            {
                var post = target.Pgc.PostCommands.Where(c => c != "0000000000000000").ToArray();
                if (post.Length == 1) return Decode(post[0], target, visited);
            }
            return Unsupported("Target menu needs multi-cell playback or has no extracted interactive screen.");
        }
        JsonObject Link(Context from, int pgc, HashSet<string> visited, int? vts = null)
        {
            var matches = contexts.Where(c => c.Vts == (vts ?? from.Vts) && c.Language == from.Language && c.Pgc.Number == pgc).ToArray();
            return matches.Length == 1 ? Menu(matches[0], visited) : Unsupported("Menu target cannot be resolved in this language/domain.");
        }
        JsonObject Decode(string hex, Context from, HashSet<string> visited)
        {
            byte[] b;
            try { b = Convert.FromHexString(hex); }
            catch (FormatException) { return Unsupported("Malformed DVD command."); }
            if (b.Length != 8) return Unsupported("Malformed DVD command length.");
            // Exact unconditional forms; conditional/register-dependent variants are never guessed.
            int word(int i) => b[i] * 256 + b[i + 1];
            if (b[0] == 0x20 && b[1] == 4 && word(2) == 0 && word(4) == 0 && b[6] < 128)
                return Link(from, word(6), visited);
            if (b[0] == 0x30 && (b[1] == 2 || b[1] == 3 || b[1] == 5) && b[4] == 0 && b[5] < 128 && word(6) == 0
                && (b[1] == 5 ? word(2) < 1024 : word(2) == 0))
            {
                int title = b[5];
                if (b[1] == 2 && from.Vts != 0) return Unsupported("Global title jump is outside the VMGM domain.");
                if (b[1] != 2)
                {
                    var matches = disc.Titles.Where(t => t.TitleSet == from.Vts && t.TitleWithinSet == title).ToArray();
                    if (from.Vts == 0 || matches.Length != 1) return Unsupported("Title-set jump has no unambiguous title target.");
                    title = matches[0].Number;
                }
                return Title(title, b[1] == 5 ? word(2) : 1);
            }
            if (b[0] == 0x30 && b[1] == 6 && b[2] < 128 && b[4] == 0 && b[5] == 0xc0 && word(6) == 0)
                return Link(from, word(2), visited, 0); // JumpSS VMGM PGC
            if (b[0] == 0x56 && b[1] == 4 && word(2) == 0 && word(4) % 1024 == 0 && word(4) / 1024 <= 36 && b[6] < 128)
            {
                var action = Link(from, word(6), visited);
                if (action["action"]!.GetValue<string>() == "navigate" && word(4) > 0)
                {
                    int focus = word(4) / 1024;
                    var target = assets[action["screen"]!.GetValue<string>()];
                    if (!target.Navigation[0].Buttons.Any(b => b.Group == 1 && b.Number == focus))
                        return Unsupported("Highlighted button is absent from the destination screen.");
                    action["focusButton"] = focus;
                }
                return action;
            }
            if (b[0] == 0x51 && b[1] is 0 or 4 && b[2] == 0 && b[3] >= 128 && word(4) == 0 && (b[1] != 0 || word(6) == 0))
            {
                int track = (b[3] & 127) + 1;
                var titleSet = disc.TitleSets.SingleOrDefault(t => t.Number == from.Vts);
                if (titleSet is null || !titleSet.Audio.Any(a => a.Number == track)) return Unsupported("Audio track is not present in this title set.");
                string target = from.Key;
                if (b[1] == 4)
                {
                    var link = Link(from, word(6), visited);
                    if (link["action"]!.GetValue<string>() != "navigate") return Unsupported("Audio selection has an unresolved linked action.");
                    target = link["screen"]!.GetValue<string>();
                }
                if (!screens.ContainsKey(target)) return Unsupported("Audio command has no interactive destination screen.");
                return new() { ["action"] = "audio", ["track"] = track, ["screen"] = target };
            }
            return Unsupported("Conditional, register-dependent or unsupported DVD VM command: " + hex);
        }
        foreach (var context in contexts.Where(c => screens.ContainsKey(c.Key)))
        {
            token.ThrowIfCancellationRequested();
            var asset = assets[context.Key];
            bool changing = asset.Navigation.Count != 1;
            foreach (var button in asset.Navigation[0].Buttons.Where(b => b.Group == 1))
            {
                var action = changing ? Unsupported("Menu highlight/actions vary over time.") : Decode(button.CommandHex, context, []);
                action["label"] = $"Button {button.Number}";
                action["commandHex"] = button.CommandHex;
                if (button.AutoAction) action["hidden"] = true;
                screens[context.Key]!["buttons"]![button.Number.ToString()] = action;
            }
        }
        // Choose only one unambiguous root menu; do not guess a home screen from duration or artwork.
        string? initial = null;
        var roots = contexts.Where(c => c.Pgc.EntryMenu == "root").ToArray();
        if (roots.Length == 1)
        {
            var home = Menu(roots[0], []);
            if (home["action"]!.GetValue<string>() == "navigate") initial = home["screen"]!.GetValue<string>();
        }
        if (initial is null) issues.Add("No unambiguous, statically resolvable root menu; initialScreen is null.");
        issues.Add("Labels are generic button numbers. DVD registers, timed transitions, resume, subtitles and multi-angle behavior are not emulated.");
        return Result(new() { ["ifoSha256"] = disc.IfoSha256, ["provenance"] = "Bounded static DVD-command analysis; no DVD VM execution.",
            ["aliases"] = new JsonObject(), ["screens"] = screens }, initial, false, issues);
    }

    internal static NavigationResult Result(JsonObject map, string? initial, bool reviewed, List<string> issues)
    {
        int supported = 0, unsupported = 0;
        foreach (var screen in map["screens"]!.AsObject())
        foreach (var button in screen.Value!["buttons"]!.AsObject())
        {
            string action = button.Value!["action"]!.GetValue<string>();
            if (action is "unsupported" or "subtitles" or "infoText")
            {
                unsupported++;
                issues.Add($"{screen.Key}/button{button.Key}: " + (button.Value["reason"]?.GetValue<string>() ?? "Subtitle/Info Text playback is not implemented; action is an intent only."));
            }
            else supported++;
        }
        string status = reviewed ? "reviewed" : supported == 0 ? "unsupported" : unsupported > 0 || initial is null ? "partial" : "resolved-static";
        return new(Profile, status, initial, map, supported, unsupported, issues);
    }
}
