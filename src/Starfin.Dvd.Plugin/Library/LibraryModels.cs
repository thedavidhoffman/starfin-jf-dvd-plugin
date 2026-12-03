namespace Starfin.Dvd.Plugin.Library;

public sealed record LibraryDefinition(Guid Id, string Path)
{
    public string Name => System.IO.Path.GetFileName(System.IO.Path.TrimEndingDirectorySeparator(Path)) is { Length: > 0 } name ? name : Path;
}

public sealed class LibraryCatalog
{
    public string SchemaVersion { get; set; } = "starfin-dvd-libraries/1";
    public List<LibraryRecord> Libraries { get; set; } = [];
    public List<LibraryDeletion> PendingDeletions { get; set; } = [];
    public Dictionary<Guid, DateTimeOffset> RetiredMetadata { get; set; } = [];
    internal IOrderedEnumerable<LibraryRecord> LibrariesByName() =>
        Libraries.OrderBy(library => library.Name, StringComparer.InvariantCultureIgnoreCase).ThenBy(library => library.Id);

    internal LibraryCatalog Copy() => new() { SchemaVersion = SchemaVersion, Libraries = Libraries.Select(l => l.Copy()).ToList(),
        PendingDeletions = PendingDeletions.Select(d => d with { DiscIds = [..d.DiscIds], MetadataIds = [..d.MetadataIds] }).ToList(),
        RetiredMetadata = new(RetiredMetadata) };
}

public sealed record LibraryDeletion(Guid LibraryId, string Name, Guid[] DiscIds, Guid[] MetadataIds);

public sealed class LibraryRecord
{
    public Guid Id { get; set; }
    public string Name { get; set; } = "";
    public string Path { get; set; } = "";
    public bool Enabled { get; set; } = true;
    public DateTimeOffset? LastScanUtc { get; set; }
    public List<string>? CollectionFolders { get; set; }
    public List<DiscRecord> Discs { get; set; } = [];
    internal LibraryRecord Copy()
    {
        var copy = (LibraryRecord)MemberwiseClone();
        copy.CollectionFolders = CollectionFolders is null ? null : [..CollectionFolders];
        copy.Discs = Discs.Select(d => d.Copy()).ToList();
        return copy;
    }
}

public sealed class DiscRecord
{
    internal DiscRecord Copy() => (DiscRecord)MemberwiseClone();
    public Guid Id { get; set; }
    public string Name { get; set; } = "";
    public string RelativePath { get; set; } = "";
    public long SourceBytes { get; set; }
    public DateTime SourceModifiedUtc { get; set; }
    public string? IfoSha256 { get; set; }
    public string State { get; set; } = "pending";
    public string? Error { get; set; }
    public string? ManifestPath { get; set; }
    public string? ProcessingProfile { get; set; }
    public string? NavigationProfile { get; set; }
    public string? NavigationStatus { get; set; }
    public DateTimeOffset? CompletedUtc { get; set; }
    public int? Year { get; set; }
    public string? PosterPath { get; set; }
    public Guid? MetadataId { get; set; }
    public int? DiscNumber { get; set; }
    public int? SideNumber { get; set; }
}

public sealed record ScanStatus(Guid? JobId, Guid? LibraryId, string State, string Stage,
    int Total, int Processed, int Imported, int Skipped, int Failed, Guid? DiscId, string? DiscName,
    DateTimeOffset? StartedUtc, DateTimeOffset? FinishedUtc)
{
    public bool Running => State is "running" or "cancelling";
    public static ScanStatus Idle => new(null, null, "idle", "No scan running.", 0, 0, 0, 0, 0, null, null, null, null);
}
