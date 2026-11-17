using System.Text.Json.Nodes;

namespace Starfin.Dvd;

public sealed record NavigationResult(string Profile, string Status, string? InitialScreen, JsonObject MenuMap,
    int SupportedButtons, int UnsupportedButtons, IReadOnlyList<string> Issues)
{
    public int MenuScreens => 0;
    public int UniqueMenuAssets => 0;
    public bool LimitReached => false;
}

/// <summary>Scans prepare assets; the native session interprets DVD commands at runtime.</summary>
public static class MenuNavigationBuilder
{
    public const string Profile = "starfin-native-session/1";
    public static NavigationResult Build(DiscManifest disc, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        return new(Profile, "session-required", null,
            new JsonObject { ["screens"] = new JsonObject(), ["aliases"] = new JsonObject() }, 0, 0,
            ["Menu actions are resolved by the server-owned libdvdnav session. Static action maps are no longer generated."]);
    }
}
