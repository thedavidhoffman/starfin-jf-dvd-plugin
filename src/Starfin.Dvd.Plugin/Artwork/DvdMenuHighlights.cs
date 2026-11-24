using Starfin.Dvd.Plugin.Library;
using System.Text.Json;
using System.Text.Json.Nodes;
using Starfin.Dvd.Plugin.Import;

namespace Starfin.Dvd.Plugin.Artwork;

internal static class DvdMenuHighlights
{
    public static JsonNode? Select(JsonElement asset, JsonElement menu)
    {
        try
        {
            if (!asset.TryGetProperty("highlightSheets", out var sheets) || sheets.ValueKind != JsonValueKind.Array
                || !menu.TryGetProperty("Palette", out var palette) || palette.ValueKind != JsonValueKind.String
                || !menu.TryGetProperty("Subtitle", out var subtitle) || !subtitle.TryGetInt32(out int selection)) return null;
            int physical = unchecked((byte)selection);
            if (physical == 255 || (physical & 0x60) != 0) return null;
            var navigation = menu.GetProperty("navigation").Deserialize<NavigationSnapshot>(LibraryStore.Json);
            if (navigation is null) return null;
            string key = NavReader.HighlightKey(navigation);
            var matches = sheets.EnumerateArray().Where(s =>
                s.GetProperty("pgc").GetInt32() == menu.GetProperty("Pgc").GetInt32()
                && s.GetProperty("cell").GetInt32() == menu.GetProperty("Cell").GetInt32()
                && s.GetProperty("subpictureStream").GetInt32() == (physical & 31)
                && s.GetProperty("palette").GetString() == palette.GetString()
                && s.GetProperty("navigationKey").GetString() == key).Take(2).ToArray();
            if (matches.Length != 1) return null;
            // The client needs only rendering data. Selection/context validation
            // belongs here, next to the authoritative native menu snapshot.
            var result = JsonNode.Parse(matches[0].GetRawText())!.AsObject();
            foreach (string name in new[] { "pgc", "cell", "subpictureStream", "palette", "navigationKey" }) result.Remove(name);
            return result;
        }
        catch (Exception e) when (e is JsonException or InvalidOperationException or KeyNotFoundException or FormatException)
        {
            return null; // corrupt/older optional artwork cannot break navigation
        }
    }
}
