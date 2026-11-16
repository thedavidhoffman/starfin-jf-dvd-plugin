using MediaBrowser.Model.Plugins;

namespace Starfin.Dvd.Plugin.Configuration;

public sealed class PluginConfiguration : BasePluginConfiguration
{
    // Empty values preserve the existing POC locations and enable automatic helper detection.
    public string IsoDirectory { get; set; } = string.Empty;
    public string RobotsIsoPath { get; set; } = string.Empty;
    public string RaidersIsoPath { get; set; } = string.Empty;

    public string? DiscPath(string discId) => discId switch
    {
        "robots-of-death-special-edition" => RobotsIsoPath?.Trim(),
        "indiana-jones-raiders-4x3" => RaidersIsoPath?.Trim(),
        _ => null
    };
}
