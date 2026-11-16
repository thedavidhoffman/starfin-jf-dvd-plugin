using System.Text.Json;
using System.Text.Json.Nodes;
using MediaBrowser.Controller;
using MediaBrowser.Controller.Plugins;
using Microsoft.Extensions.DependencyInjection;
using Starfin.Dvd.Plugin.Configuration;
using Starfin.Dvd.Plugin.Import;

namespace Starfin.Dvd.Plugin;

public interface IDvdDiscProvider
{
    DemoDisc? Find(string discId);
}

public interface IDvdDemoProvider : IDvdDiscProvider
{
    IReadOnlyList<DemoDisc> Discs { get; }
}

public sealed class DemoProvider : IDvdDemoProvider
{
    public IReadOnlyList<DemoDisc> Discs { get; }
    public DemoDisc? Find(string discId) => Discs.FirstOrDefault(d => d.DiscId == discId);
    public DemoProvider()
    {
        using var stream = typeof(DemoProvider).Assembly.GetManifestResourceStream("Starfin.Dvd.Demo.registry.json")
            ?? throw new InvalidOperationException("The demo registry is missing.");
        using var registry = JsonDocument.Parse(stream);
        Discs = registry.RootElement.EnumerateArray().Select(d => new DemoDisc(d)).ToArray();
    }
}

public sealed class DemoDisc
{
    private readonly string? _prefix;
    private readonly Func<string, Stream?>? _openAsset;
    private readonly HashSet<string> _assets;
    public string DiscId { get; }
    public string Name { get; }
    public string IsoFileName { get; }
    public IReadOnlySet<int> PlayableTitles { get; }
    public JsonElement Manifest { get; }
    public string? SourcePath { get; }
    public DateTime? SourceModifiedUtc { get; }
    public bool SourceCurrent { get; } = true;
    public string? Generation { get; }
    public string Route => $"Starfin/Dvd/{(SourcePath is null ? "Demos" : "Discs")}/{DiscId}";

    public DemoDisc(string id, string name, string sourcePath, DateTime sourceModifiedUtc, bool sourceCurrent,
        string generation, JsonElement manifest, IReadOnlySet<int> playableTitles, Func<string, Stream?> openAsset)
    {
        DiscId = id; Name = name; SourcePath = sourcePath; IsoFileName = Path.GetFileName(sourcePath);
        SourceModifiedUtc = sourceModifiedUtc; SourceCurrent = sourceCurrent; Generation = generation;
        Manifest = manifest; PlayableTitles = playableTitles; _openAsset = openAsset;
        _assets = manifest.GetProperty("assets").EnumerateArray().Select(a => a.GetProperty("fileName").GetString()!).ToHashSet(StringComparer.Ordinal);
    }

    public DemoDisc(JsonElement definition)
    {
        DiscId = definition.GetProperty("id").GetString()!;
        Name = definition.GetProperty("name").GetString()!;
        IsoFileName = definition.GetProperty("isoFileName").GetString()!;
        PlayableTitles = definition.GetProperty("playableTitles").EnumerateArray().Select(n => n.GetInt32()).ToHashSet();
        _prefix = $"Starfin.Dvd.Demo.{DiscId}.";
        using var stream = typeof(DemoProvider).Assembly.GetManifestResourceStream(_prefix + "manifest.json")
            ?? throw new InvalidOperationException("The DVD demo fixture is missing.");
        using var document = JsonDocument.Parse(stream);
        var manifest = JsonNode.Parse(document.RootElement.GetRawText())!;
        foreach (var node in manifest["disc"]!["menuAssets"]!.AsArray())
        {
            var asset = node!.AsObject();
            if (asset["previewVideo"] is not null)
                asset["previewLoop"] = $"Starfin/Dvd/Demos/{DiscId}/Loops/{asset["id"]!.GetValue<string>()}/index.m3u8";
        }
        Manifest = JsonSerializer.SerializeToElement(manifest);
        _assets = Manifest.GetProperty("assets").EnumerateArray()
            .Select(a => a.GetProperty("fileName").GetString()!).ToHashSet(StringComparer.Ordinal);
    }

    public Stream? OpenAsset(string name) => _assets.Contains(name)
        ? _openAsset is null ? typeof(DemoProvider).Assembly.GetManifestResourceStream(_prefix + name) : _openAsset(name) : null;
}

public sealed class ServiceRegistrator : IPluginServiceRegistrator
{
    public void RegisterServices(IServiceCollection serviceCollection, IServerApplicationHost applicationHost)
    {
        serviceCollection.AddSingleton<IDvdDemoProvider, DemoProvider>();
        serviceCollection.AddSingleton<ScannedDiscProvider>();
        serviceCollection.AddSingleton<IDvdDiscProvider, AllDiscProvider>();
        serviceCollection.AddSingleton<MenuLoopManager>();
        serviceCollection.AddSingleton<DvdFfmpegDiscovery>();
        serviceCollection.AddHostedService<DvdReaderWarmup>();
        serviceCollection.AddSingleton<ImportPaths>();
        serviceCollection.AddSingleton<LibraryStore>();
        serviceCollection.AddSingleton<OperationLog>();
        serviceCollection.AddSingleton<LibraryScanner>();
        serviceCollection.AddHostedService(services => services.GetRequiredService<LibraryScanner>());
        serviceCollection.AddSingleton<DvdPlaybackSettings>(services =>
        {
            var discovery = services.GetRequiredService<DvdFfmpegDiscovery>();
            PluginConfiguration Current() => Plugin.Instance?.Configuration ?? new PluginConfiguration();
            discovery.GetStatus();
            return new DvdPlaybackSettings
            {
                ConfigurationProvider = Current,
                FfmpegProvider = () => discovery.GetStatus().Path ?? string.Empty
            };
        });
        serviceCollection.AddSingleton<DvdPlaybackSource>();
        serviceCollection.AddSingleton<DvdPlaybackManager>();
    }
}
