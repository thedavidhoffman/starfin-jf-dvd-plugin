using MediaBrowser.Common.Configuration;

namespace Starfin.Dvd.Plugin.Import;

public sealed class ImportPaths
{
    public string Root { get; }
    public string Scratch { get; }
    public ImportPaths(IApplicationPaths paths) : this(Path.Combine(paths.DataPath, "starfin-dvd"),
        Path.Combine(paths.TempDirectory, "starfin-dvd-import")) { }
    public ImportPaths(string root, string scratch)
    {
        Root = Path.GetFullPath(root);
        Scratch = Path.GetFullPath(scratch);
    }

    public static StringComparison PathComparison => OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
    public static StringComparer PathComparer => OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal;
    internal static string NormalizeRelativePath(string path) => path.Replace(Path.AltDirectorySeparatorChar, Path.DirectorySeparatorChar);

    public static void RejectReparseAncestors(string path, string root)
    {
        string current = Path.GetFullPath(path), boundary = Path.GetFullPath(root);
        if (!Within(current, boundary) && !string.Equals(current, boundary, PathComparison)) throw new IOException("Path leaves generated data.");
        while (true)
        {
            if (Directory.Exists(current) && File.GetAttributes(current).HasFlag(FileAttributes.ReparsePoint))
                throw new IOException("Generated data directory is a symbolic link or junction; cleanup deferred.");
            if (string.Equals(current, boundary, PathComparison)) break;
            current = Path.GetDirectoryName(current)!;
        }
    }
    public static bool Within(string path, string root) => Path.GetFullPath(path).StartsWith(
        Path.TrimEndingDirectorySeparator(Path.GetFullPath(root)) + Path.DirectorySeparatorChar, PathComparison);

    public static void DeleteOwnedDirectory(string path, string root)
    {
        if (!Within(path, root)) throw new IOException("Refusing cleanup outside the owned data directory.");
        if (!Directory.Exists(path)) return;
        if (File.GetAttributes(path).HasFlag(FileAttributes.ReparsePoint)) { Directory.Delete(path); return; }
        // Never traverse symlinks/junctions during cleanup.
        foreach (var entry in new DirectoryInfo(path).EnumerateFileSystemInfos())
        {
            if (entry.Attributes.HasFlag(FileAttributes.ReparsePoint))
            {
                if (entry is DirectoryInfo link) link.Delete(); else entry.Delete();
            }
            else if (entry is DirectoryInfo directory) DeleteOwnedDirectory(directory.FullName, root);
            else entry.Delete();
        }
        Directory.Delete(path);
    }
}
