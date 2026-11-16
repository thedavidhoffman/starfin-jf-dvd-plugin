using MediaBrowser.Common.Configuration;
using MediaBrowser.Common.Plugins;
using MediaBrowser.Model.Plugins;
using MediaBrowser.Model.Serialization;
using Starfin.Dvd.Plugin.Configuration;

namespace Starfin.Dvd.Plugin;

// Scaffold follows jellyfin/jellyfin-plugin-template, adapted for the fixture POC.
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

    public override void UpdateConfiguration(BasePluginConfiguration configuration)
    {
        if (configuration is not PluginConfiguration config) throw new ArgumentException("Invalid Starfin DVD configuration.");
        config.IsoDirectory = ValidatePath(config.IsoDirectory, "DVD folder");
        config.RobotsIsoPath = ValidatePath(config.RobotsIsoPath, "Robots ISO");
        config.RaidersIsoPath = ValidatePath(config.RaidersIsoPath, "Raiders ISO");
        base.UpdateConfiguration(config);
    }

    private static string ValidatePath(string? value, string label)
    {
        string path = value?.Trim() ?? string.Empty;
        if (path.Length == 0) return path;
        if (!Path.IsPathFullyQualified(path) || path.IndexOfAny(Path.GetInvalidPathChars()) >= 0)
            throw new ArgumentException($"{label} must be an absolute path on the Jellyfin server.");
        // Missing/offline sources can be saved; readiness is reported separately.
        return Path.GetFullPath(path);
    }

    public override string Name => "Starfin DVD";
    public override string Description => "Play DVD ISO images through the Starfin Roku client for Jellyfin, with interactive original DVD menus, chapter navigation, audio selection, and access to bonus features. Starfin DVD handles DVD processing and streaming on your Jellyfin server.";
    public override Guid Id => new("ac620b96-557e-44ee-874f-59d66172a67b");
}
