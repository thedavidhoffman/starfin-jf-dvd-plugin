namespace Starfin.Dvd;

/// <summary>Prepares interactive menu media; standalone menu-domain video is streamed by the DVD VM.</summary>
public static class MenuAssetSelection
{
    public static IReadOnlyList<MenuAsset> Select(DiscManifest manifest)
    {
        static (int, uint, uint) Key(MenuAsset asset) => (asset.TitleSet, asset.FirstSector, asset.LastSector);
        var interactive = manifest.MenuAssets.Where(a => a.Navigation.Count > 0).Select(Key).ToHashSet();
        var companions = new HashSet<(int, uint, uint)>();
        void IncludeBackgrounds(int titleSet, IEnumerable<MenuLanguage> languages)
        {
            foreach (var language in languages)
            foreach (var pgc in language.ProgramChains)
            {
                // Scope by title set and actual PGC cell membership, not PGC numbers or display labels.
                if (!pgc.Cells.Any(c => interactive.Contains((titleSet, c.FirstSector, c.LastSector)))) continue;
                foreach (var cell in pgc.Cells) companions.Add((titleSet, cell.FirstSector, cell.LastSector));
            }
        }
        IncludeBackgrounds(0, manifest.VideoManagerMenus);
        foreach (var set in manifest.TitleSets) IncludeBackgrounds(set.Number, set.Menus);
        // Preserve the existing short/dummy-cell exclusion for noninteractive companions.
        // Do not follow Next/Previous/VM jumps: they also link to trailers and other content.
        return manifest.MenuAssets.Where(a => interactive.Contains(Key(a))
            || a.Seconds >= 3 && companions.Contains(Key(a))).ToArray();
    }
}
