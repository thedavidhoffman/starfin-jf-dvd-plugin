namespace Starfin.Dvd;

public sealed record AudioTrack(int Number, string Codec, string? Language, int Channels, int SampleRate,
    int CodeExtension, string RawAttributes);
public sealed record SubtitleTrack(int Number, string? Language, int CodeExtension, string RawAttributes);
public sealed record VideoInfo(string Standard, string AspectRatio, int Width, int Height);
public sealed record Cell(int Number, double Seconds, uint FirstSector, uint LastSector,
    int VobId, int CellId, int BlockType, int BlockMode, int StillSeconds, int CommandNumber);
public sealed record Chapter(int Number, int Pgc, int Program, int StartCell, double? StartSecondsInPgc);
public sealed record StreamMapping(int TrackNumber, string Control);
public sealed class Pgc
{
    public int Number { get; init; }
    public int EntryId { get; init; }
    public string? EntryMenu { get; init; }
    public double Seconds { get; init; }
    public int Next { get; init; }
    public int Previous { get; init; }
    public int GoUp { get; init; }
    public int StillSeconds { get; init; }
    public int PlaybackMode { get; init; }
    public List<int> ProgramStartCells { get; init; } = [];
    public List<Cell> Cells { get; init; } = [];
    public List<StreamMapping> AudioMappings { get; init; } = [];
    public List<StreamMapping> SubtitleMappings { get; init; } = [];
    public List<string> PaletteYCrCb { get; init; } = [];
    public List<string> PreCommands { get; init; } = [];
    public List<string> PostCommands { get; init; } = [];
    public List<string> CellCommands { get; init; } = [];
}
public sealed record MenuLanguage(string Language, int ExistsMask, List<Pgc> ProgramChains);
public sealed record TitleSet(int Number, VideoInfo Video, VideoInfo MenuVideo, List<AudioTrack> Audio,
    List<SubtitleTrack> Subtitles, List<Pgc> ProgramChains, List<MenuLanguage> Menus);
public sealed class Title
{
    public int Number { get; init; }
    public int TitleSet { get; init; }
    public int TitleWithinSet { get; init; }
    public int Angles { get; init; }
    public int PlaybackFlags { get; init; }
    public int DeclaredChapterCount { get; init; }
    public string? Label { get; set; }
    public string Classification { get; set; } = "unclassified";
    public string ClassificationEvidence { get; set; } = "No semantic label in parsed IFO tables.";
    public double? PlayableDurationSeconds { get; set; }
    public double? LinearDurationSeconds { get; init; }
    public string DurationBasis { get; init; } = "Unknown";
    public List<Chapter> Chapters { get; init; } = [];
    public List<int> Pgcs { get; init; } = [];
}
public sealed record Button(int Number, int Group, int X, int Y, int Width, int Height,
    int Up, int Down, int Left, int Right, bool AutoAction, int ColorIndex, string CommandHex);
public sealed record NavigationSnapshot(uint Sector, int HighlightStatus, uint StartPts90k,
    uint EndPts90k, int GroupCount, string GroupDisplayTypesHex, int ButtonOffset,
    int ForcedSelect, int ForcedActivate, List<string> HighlightColors, List<Button> Buttons);
public sealed class MenuAsset
{
    public List<MenuHighlightSheet> HighlightSheets { get; set; } = [];
    public required string Id { get; init; }
    public int TitleSet { get; init; }
    public required string SourceFile { get; init; }
    public uint FirstSector { get; init; }
    public uint LastSector { get; init; }
    public double Seconds { get; init; }
    public List<string> UsedBy { get; init; } = [];
    public List<NavigationSnapshot> Navigation { get; set; } = [];
    public string? Vob { get; set; }
    public string? Image { get; set; }
    public string? PreviewVideo { get; set; }
    public List<string> Warnings { get; init; } = [];
}
public sealed record HighlightRect(int X, int Y, int Width, int Height);
public sealed record HighlightSprite(int ButtonId, string State, HighlightRect Source, HighlightRect Destination);
public sealed record MenuHighlightSheet(string Path, int Width, int Height, int SourceWidth, int SourceHeight,
    int Pgc, int Cell, int SubpictureStream, string Palette, string NavigationKey, List<HighlightSprite> Sprites)
{
    public string SchemaVersion => "starfin-dvd-highlight-sheet/1";
    public int ButtonGroup => 1;
}
public sealed class DiscManifest
{
    public string SchemaVersion { get; init; } = "0.1-experimental";
    public required string SourceFileName { get; init; }
    public long SourceBytes { get; init; }
    public DateTime SourceModifiedUtc { get; init; }
    public required string VolumeLabel { get; init; }
    public required string IfoSha256 { get; init; }
    public string IdentityBasis { get; init; } = "SHA-256 of ordered IFO names and contents; not a full ISO hash.";
    public List<Title> Titles { get; init; } = [];
    public List<TitleSet> TitleSets { get; init; } = [];
    public List<MenuLanguage> VideoManagerMenus { get; init; } = [];
    public VideoInfo? VideoManagerMenuVideo { get; init; }
    public Pgc? FirstPlay { get; init; }
    public List<MenuAsset> MenuAssets { get; init; } = [];
    public List<string> Warnings { get; init; } = [
        "Static inspection only: DVD VM commands are preserved, not executed. Labels and targets are not inferred from commands.",
        "Longest title is only a main-feature candidate. Other titles are not automatically confirmed extras.",
        "Menu snapshots preserve distinct button layouts, not a complete time-dependent navigation simulation.",
        "Preview assets are local samples, not a validated Roku/Jellyfin playback contract."
    ];
}
