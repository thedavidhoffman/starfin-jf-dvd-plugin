using MediaBrowser.Common.Configuration;
using MediaBrowser.Controller.Configuration;

namespace Starfin.Dvd.Plugin.Configuration;

/// <summary>Read Jellyfin preferences without changing server configuration.</summary>
public sealed class DvdEncodingSettings(IServerConfigurationManager configuration)
{
    public DvdEncodingPreferences Snapshot()
    {
        var options = configuration.GetEncodingOptions();
        return new(options.HardwareAccelerationType.ToString(), options.EnableHardwareEncoding,
            options.QsvDevice ?? "", options.VaapiDevice ?? "");
    }
}
