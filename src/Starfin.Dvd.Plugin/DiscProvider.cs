using System.Text.Json;
using MediaBrowser.Controller;
using MediaBrowser.Controller.Plugins;
using Microsoft.Extensions.DependencyInjection;
using Starfin.Dvd.Plugin.Configuration;
using Starfin.Dvd.Plugin.Import;

namespace Starfin.Dvd.Plugin;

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

public sealed class ServiceRegistrator : IPluginServiceRegistrator
{
    public void RegisterServices(IServiceCollection serviceCollection, IServerApplicationHost applicationHost)
    {
        serviceCollection.AddSingleton<ScannedDiscProvider>();
        serviceCollection.AddSingleton<IDvdDiscProvider>(s => s.GetRequiredService<ScannedDiscProvider>());
        serviceCollection.AddSingleton<MenuLoopManager>();
        serviceCollection.AddSingleton<DvdFfmpegDiscovery>();
        serviceCollection.AddSingleton<DvdEncodingSettings>();
        serviceCollection.AddSingleton<DvdFilterCapabilities>();
        serviceCollection.AddHostedService(s => s.GetRequiredService<DvdFilterCapabilities>());
        serviceCollection.AddHostedService<DvdReaderWarmup>();
        serviceCollection.AddSingleton<ImportPaths>();
        serviceCollection.AddSingleton<LibraryStore>();
        serviceCollection.AddSingleton<OperationLog>();
        serviceCollection.AddSingleton<DvdBookmarkStore>();
        serviceCollection.AddSingleton<ArtworkStore>();
        serviceCollection.AddHostedService(s => s.GetRequiredService<ArtworkStore>());
        serviceCollection.AddHttpClient();
        serviceCollection.AddSingleton<MetadataStore>();
        serviceCollection.AddSingleton<IMetadataLookup, JellyfinMetadataLookup>();
        serviceCollection.AddSingleton<MetadataService>();
        serviceCollection.AddSingleton<LibraryScanner>();
        serviceCollection.AddSingleton<LibraryCleanup>();
        serviceCollection.AddHostedService(s => s.GetRequiredService<LibraryCleanup>());
        serviceCollection.AddHostedService(services => services.GetRequiredService<LibraryScanner>());
        serviceCollection.AddSingleton<DvdPlaybackSettings>(services =>
        {
            var discovery = services.GetRequiredService<DvdFfmpegDiscovery>();
            discovery.GetStatus();
            return new DvdPlaybackSettings
            {
                FfmpegProvider = () => discovery.GetStatus().Path ?? string.Empty
            };
        });
        serviceCollection.AddSingleton<DvdPlaybackSource>();
        serviceCollection.AddSingleton<DvdSessionManager>();
    }
}
