using System.Text.Json;

namespace Starfin.Dvd.Plugin.Library;

public interface IDvdDiscProvider { DvdDisc? Find(string discId); bool IsAvailable(string discId) => Find(discId) is not null; }

public sealed class DvdDisc(string id, string name, string sourcePath, DateTime sourceModifiedUtc,
    bool sourceCurrent, string generation, JsonElement manifest, Func<string, Stream?> openAsset)
{
    public string DiscId { get; } = id;
    public string Name { get; } = name;
    public string SourcePath { get; } = sourcePath;
    public DateTime SourceModifiedUtc { get; } = sourceModifiedUtc;
    public bool SourceCurrent { get; } = sourceCurrent;
    public string Generation { get; } = generation;
    public JsonElement Manifest { get; } = manifest;
    public string Route => $"Starfin/Dvd/Discs/{DiscId}";
    public Stream? OpenAsset(string name) => openAsset(name);
}

