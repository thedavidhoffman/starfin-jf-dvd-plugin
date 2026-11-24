using DiscUtils.Udf;
using System.Security.Cryptography;
using System.Text;
using System.Diagnostics;

namespace Starfin.Dvd;

public sealed class DiscInspector : IDisposable
{
    private readonly FileStream iso;
    private readonly UdfReader fs;
    private readonly FileInfo source;
    public DiscInspector(string path)
    {
        source = new(path);
        iso = new(path, FileMode.Open, FileAccess.Read, FileShare.Read);
        try { fs = new(iso); }
        catch { iso.Dispose(); throw; }
    }
    public void Dispose() { fs.Dispose(); iso.Dispose(); }
    public DiscManifest Inspect(Action<string, double>? timing = null, CancellationToken cancellationToken = default,
        Action<string>? progress = null)
    {
        var clock = Stopwatch.StartNew();
        var ifos = new SortedDictionary<string, byte[]>(StringComparer.Ordinal);
        foreach (var name in fs.GetFiles(@"\VIDEO_TS").Where(p => p.EndsWith(".IFO", StringComparison.OrdinalIgnoreCase)))
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (fs.GetFileLength(name) > 32 * 1024 * 1024) throw new InvalidDataException("IFO exceeds inspection limit.");
            using var file = fs.OpenFile(name, FileMode.Open, FileAccess.Read);
            using var memory = new MemoryStream(); file.CopyTo(memory);
            ifos.Add(Path.GetFileName(name).ToUpperInvariant(), memory.ToArray());
        }
        if (!ifos.TryGetValue("VIDEO_TS.IFO", out var managerBytes)) throw new InvalidDataException("No VIDEO_TS.IFO found.");
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        foreach (var pair in ifos) { hash.AppendData(Encoding.UTF8.GetBytes(pair.Key + "\0")); hash.AppendData(pair.Value); }
        var structureWarnings = new List<string>();
        var manager = new IfoReader(managerBytes, IfoReadPolicy.PreserveAuthoredAnomalies, message => structureWarnings.Add($"VIDEO_TS.IFO: {message}")); manager.Expect("DVDVIDEO-VMG");
        var sets = new List<TitleSet>(); var readers = new Dictionary<int, IfoReader>();
        int setCount = manager.U16(0x3e);
        if (setCount > 99) throw new InvalidDataException("Invalid title-set count.");
        for (int i = 1; i <= setCount; i++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            string ifoName = $"VTS_{i:00}_0.IFO";
            var reader = new IfoReader(ifos[ifoName], IfoReadPolicy.PreserveAuthoredAnomalies, message => structureWarnings.Add($"{ifoName}: {message}")); reader.Expect("DVDVIDEO-VTS");
            readers.Add(i, reader);
            sets.Add(new(i, reader.Video(0x200), reader.Video(0x100), reader.Audio(), reader.Subtitles(),
                reader.PgcTable(reader.SectorPointer(0xcc)), reader.Menus(reader.SectorPointer(0xd0))));
        }
        var titles = new List<Title>();
        int titleTable = manager.SectorPointer(0xc4);
        if (titleTable == 0) throw new InvalidDataException("No title table.");
        var titleReader = manager.Table(titleTable, 12);
        int titleCount = titleReader.U16(titleTable);
        if (titleCount > 99) throw new InvalidDataException("Invalid title count.");
        for (int i = 0; i < titleCount; i++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            int p = titleTable + 8 + i * 12, vts = manager.U8(p + 6), localTitle = manager.U8(p + 7);
            var set = sets.Single(x => x.Number == vts);
            var chapters = readers[vts].Chapters(localTitle, set.ProgramChains);
            var pgcs = chapters.Select(x => x.Pgc).Distinct().ToList();
            var pgc = pgcs.Count == 1 ? set.ProgramChains.Single(x => x.Number == pgcs[0]) : null;
            bool reversedCells = set.ProgramChains.Where(c => pgcs.Contains(c.Number))
                .Any(c => c.Cells.Any(cell => cell.LastSector < cell.FirstSector));
            bool linear = !reversedCells && pgc != null && pgc.PlaybackMode == 0 && pgc.Cells.All(c => c.BlockType == 0)
                && pgc.ProgramStartCells.All(c => c >= 1 && c <= pgc.Cells.Count) && (manager.U8(p) & 0x40) == 0;
            titles.Add(new() { Number = i + 1, TitleSet = vts, TitleWithinSet = localTitle, Angles = manager.U8(p + 1),
                PlaybackFlags = manager.U8(p), DeclaredChapterCount = manager.U16(p + 2), Chapters = chapters, Pgcs = pgcs,
                LinearDurationSeconds = linear ? pgc!.Seconds : null,
                DurationBasis = reversedCells ? "Reversed cell sector range in a referenced PGC: chapter timing and linear duration unavailable."
                    : linear ? "Single sequential PGC declared duration; navigation commands not executed." : "Nonlinear or multiple-PGC title: no duration inferred." });
        }
        foreach (var title in titles)
        {
            if (title.Pgcs.Count != 1) continue;
            var authoredTiming = AuthoredTitleTimeline.AnalyzeTitle(title, titles, sets.Single(s => s.Number == title.TitleSet)).Timeline;
            title.PlayableDurationSeconds = authoredTiming?.DurationSeconds;
            if (authoredTiming is not null)
                for (int chapter = 0; chapter < title.Chapters.Count; chapter++)
                    if (authoredTiming.CellStarts.TryGetValue(title.Chapters[chapter].StartCell, out double start))
                        title.Chapters[chapter] = title.Chapters[chapter] with { StartSecondsInPgc = start };
        }
        var main = titles.Where(t => t.LinearDurationSeconds > 60).MaxBy(t => t.LinearDurationSeconds);
        foreach (var t in titles)
        {
            t.Classification = t == main ? "main-feature-candidate" : t.LinearDurationSeconds < 2 ? "short-or-dummy-candidate" : "additional-title-candidate";
            if (t == main) t.ClassificationEvidence = "Longest declared sequential title; requires menu/content confirmation.";
        }
        var menus = manager.Menus(manager.SectorPointer(0xc8));
        var assets = new Dictionary<string, MenuAsset>();
        AddMenuAssets(assets, 0, menus, structureWarnings);
        foreach (var set in sets) AddMenuAssets(assets, set.Number, set.Menus, structureWarnings);
        timing?.Invoke("ifoReadAndStructureMs", clock.Elapsed.TotalMilliseconds);
        clock.Restart();
        progress?.Invoke("Scanning menus");
        foreach (var asset in assets.Values)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (!fs.FileExists(asset.SourceFile)) { asset.Warnings.Add("Menu VOB is missing."); continue; }
            using var vob = fs.OpenFile(asset.SourceFile, FileMode.Open, FileAccess.Read);
            if (checked(((long)asset.LastSector + 1) * 2048) > vob.Length) throw new InvalidDataException("Menu cell exceeds VOB.");
            asset.Navigation = NavReader.Scan(vob, asset.FirstSector, asset.LastSector, cancellationToken);
        }
        timing?.Invoke("menuNavigationScanMs", clock.Elapsed.TotalMilliseconds);
        var manifest = new DiscManifest { SourceFileName = source.Name, SourceBytes = source.Length,
            SourceModifiedUtc = source.LastWriteTimeUtc, VolumeLabel = fs.VolumeLabel ?? "",
            IfoSha256 = Convert.ToHexString(hash.GetHashAndReset()).ToLowerInvariant(), Titles = titles, TitleSets = sets,
            VideoManagerMenus = menus, VideoManagerMenuVideo = manager.Video(0x100),
            FirstPlay = manager.U32(0x84) == 0 ? null : manager.ProgramChain(checked((int)manager.U32(0x84)), 0),
            MenuAssets = assets.Values.ToList() };
        manifest.Warnings.AddRange(structureWarnings);
        foreach (var t in titles.Where(t => t.DeclaredChapterCount != t.Chapters.Count))
            manifest.Warnings.Add($"Title {t.Number}: declared chapter count differs from PTT table.");
        return manifest;
    }
    internal static void AddMenuAssets(Dictionary<string, MenuAsset> assets, int vts,
        List<MenuLanguage> languages, List<string> warnings)
    {
        string vob = vts == 0 ? @"\VIDEO_TS\VIDEO_TS.VOB" : $@"\VIDEO_TS\VTS_{vts:00}_0.VOB";
        foreach (var language in languages)
        foreach (var pgc in language.ProgramChains)
        foreach (var cell in pgc.Cells)
        {
            if (cell.LastSector < cell.FirstSector)
            {
                warnings.Add($"VTS {vts}, {language.Language}/pgc{pgc.Number}/cell{cell.Number}: reversed cell sector range {cell.FirstSector}..{cell.LastSector}; menu asset skipped.");
                continue;
            }
            string id = $"menu-vts{vts:00}-s{cell.FirstSector}-e{cell.LastSector}";
            if (!assets.TryGetValue(id, out var asset))
            {
                asset = new() { Id = id, TitleSet = vts, SourceFile = vob, FirstSector = cell.FirstSector,
                    LastSector = cell.LastSector, Seconds = cell.Seconds };
                assets.Add(id, asset);
            }
            asset.UsedBy.Add($"{language.Language}/pgc{pgc.Number}/cell{cell.Number}");
        }
    }

    public void Extract(MenuAsset asset, string destination, CancellationToken cancellationToken = default)
    {
        using var input = fs.OpenFile(asset.SourceFile, FileMode.Open, FileAccess.Read);
        long start = checked((long)asset.FirstSector * 2048), count = checked(((long)asset.LastSector - asset.FirstSector + 1) * 2048);
        if (start < 0 || count <= 0 || start + count > input.Length) throw new InvalidDataException("Invalid extraction range.");
        input.Position = start;
        using var output = File.Create(destination);
        var buffer = new byte[128 * 1024];
        while (count > 0)
        {
            cancellationToken.ThrowIfCancellationRequested();
            int n = input.Read(buffer, 0, (int)Math.Min(count, buffer.Length));
            if (n == 0) throw new EndOfStreamException();
            output.Write(buffer, 0, n); count -= n;
        }
    }
}
