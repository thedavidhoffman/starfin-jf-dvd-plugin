using MediaBrowser.Common.Configuration;
using MediaBrowser.Common.Plugins;
using MediaBrowser.Model.Plugins;
using MediaBrowser.Model.Serialization;
using Starfin.Dvd.Plugin.Configuration;

namespace Starfin.Dvd.Plugin;

// Jellyfin plugin entry point.
public sealed class Plugin : BasePlugin<PluginConfiguration>, IHasWebPages
{
    public static Plugin? Instance { get; private set; }

    public Plugin(IApplicationPaths paths, IXmlSerializer serializer) : base(paths, serializer)
    {
        Instance = this;
    }

    public IEnumerable<PluginPageInfo> GetPages() =>
    [
        new PluginPageInfo
        {
            Name = "starfin-dvd",
            DisplayName = "Starfin DVD",
            EmbeddedResourcePath = "Starfin.Dvd.Plugin.Configuration.configPage.html"
        }
    ];

    public override string Name => "Starfin DVD";
    public override string Description => "Play DVD ISO images through the Starfin Roku client for Jellyfin, with interactive original DVD menus, chapter navigation, audio selection, and access to bonus features. Starfin DVD handles DVD processing and streaming on your Jellyfin server.";
    public override Guid Id => new("ac620b96-557e-44ee-874f-59d66172a67b");
}
