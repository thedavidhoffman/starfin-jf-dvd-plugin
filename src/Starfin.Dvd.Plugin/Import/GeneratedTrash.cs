namespace Starfin.Dvd.Plugin.Import;

// Rename under ownership locks; recursive deletion happens after those locks are released.
internal static class GeneratedTrash
{
    internal static string PathFor(string root, string category, Guid id) =>
        Path.Combine(root, "trash", category + "-" + id.ToString("N"));

    internal static void Detach(string root, string source, string category, Guid id)
    {
        ImportPaths.RejectReparseAncestors(Path.GetDirectoryName(source)!, root);
        string trash = Path.Combine(root, "trash");
        ImportPaths.RejectReparseAncestors(trash, root);
        string target = PathFor(root, category, id);
        if (!Directory.Exists(source)) return;
        if (Directory.Exists(target)) throw new IOException("Previous generated trash must be removed before another directory can be detached.");
        Directory.CreateDirectory(trash);
        Directory.Move(source, target);
    }

    internal static void Purge(string root, string category, Guid id)
    {
        string trash = Path.Combine(root, "trash");
        ImportPaths.RejectReparseAncestors(trash, root);
        ImportPaths.DeleteOwnedDirectory(PathFor(root, category, id), trash);
    }
}
