namespace Starfin.Dvd.Plugin.Configuration;

internal static class DvdNativeHost
{
    internal static string ExecutablePath { get; } = Path.Combine(
        Path.GetDirectoryName(typeof(DvdNativeHost).Assembly.Location)!,
        "dvdnav",
        OperatingSystem.IsWindows() ? "Starfin.Dvd.NativeHost.exe" : "Starfin.Dvd.NativeHost");
}
