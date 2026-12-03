namespace Starfin.Dvd.Plugin.Import;

internal sealed record IsoScanSource(string FullPath, string RelativePath)
{
    internal static IsoScanSource FromPath(string root, string fullPath) =>
        new(fullPath, ImportPaths.NormalizeRelativePath(Path.GetRelativePath(root, fullPath)));
}

/// <summary>Discovered sources and the limits of what their scan verified.</summary>
internal sealed class IsoScanInventory(IReadOnlyList<IsoScanSource> sources, IEnumerable<string> unverifiedPaths)
{
    private readonly HashSet<string> unverified = unverifiedPaths.Select(ImportPaths.NormalizeRelativePath).ToHashSet(ImportPaths.PathComparer);
    internal IReadOnlyList<IsoScanSource> Sources { get; } = sources;
    internal IReadOnlySet<string> RelativePaths { get; } = sources.Select(source => source.RelativePath).ToHashSet(ImportPaths.PathComparer);
    internal bool Complete => unverified.Count == 0;

    internal bool IsConfirmedMissing(string relativePath)
    {
        string path = ImportPaths.NormalizeRelativePath(relativePath);
        return !RelativePaths.Contains(path) && !unverified.Any(parent => IsAtOrBelow(path, parent));
    }

    internal bool IsFullyVerified(string relativeFolder)
    {
        string folder = ImportPaths.NormalizeRelativePath(relativeFolder);
        return !unverified.Any(path => IsAtOrBelow(folder, path) || IsAtOrBelow(path, folder));
    }

    private static bool IsAtOrBelow(string path, string parent) => string.Equals(path, parent, ImportPaths.PathComparison) ||
        path.StartsWith(parent + Path.DirectorySeparatorChar, ImportPaths.PathComparison);
}
