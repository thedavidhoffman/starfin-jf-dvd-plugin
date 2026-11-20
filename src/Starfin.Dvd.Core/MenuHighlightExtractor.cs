using System.Globalization;

namespace Starfin.Dvd;

/// <summary>Renders authored static masks with context-specific PCI colors. No title-specific rules.</summary>
public static class MenuHighlightExtractor
{
    public static void Export(DiscManifest manifest, MenuAsset asset, string vob, string output,
        string imageFolder, Action<string> progress, CancellationToken token)
    {
        asset.HighlightSheets.Clear();
        if (asset.Navigation.Count == 0) return;
        var written = new List<string>();
        try
        {
            using var input = File.OpenRead(vob);
            var streams = DvdSubpictureDecoder.Read(input, token, asset.Seconds);
            var set = manifest.TitleSets.SingleOrDefault(t => t.Number == asset.TitleSet);
            var video = asset.TitleSet == 0 ? manifest.VideoManagerMenuVideo : set?.MenuVideo;
            if (video is null) throw new InvalidDataException("Menu video geometry is missing.");
            var languages = asset.TitleSet == 0 ? manifest.VideoManagerMenus : set!.Menus;
            var keys = new HashSet<string>(StringComparer.Ordinal);
            var reasons = new HashSet<string>(StringComparer.Ordinal);
            long pixels = 0;
            foreach (var language in languages)
            foreach (var pgc in language.ProgramChains)
            foreach (var cell in pgc.Cells.Where(c => c.FirstSector == asset.FirstSector && c.LastSector == asset.LastSector))
            foreach (var mapping in pgc.SubtitleMappings)
            {
                token.ThrowIfCancellationRequested();
                if (!uint.TryParse(mapping.Control, NumberStyles.HexNumber, CultureInfo.InvariantCulture, out uint control))
                { reasons.Add("Invalid PGC subpicture mapping."); continue; }
                int stream = (int)((control >> (video.AspectRatio == "16:9" ? 16 : 24)) & 31);
                if (!streams.TryGetValue(stream, out var decoded) || decoded.Bitmap is null)
                { reasons.Add(decoded?.Error ?? "No complete subpicture in this menu cell."); continue; }
                string palette = Palette(pgc.PaletteYCrCb);
                foreach (var nav in asset.Navigation)
                {
                    // A static PNG must already be present when this authored
                    // highlight interval starts. Do not display a later SPU early.
                    if (decoded.StartPts90k is not uint start || unchecked((int)(start - nav.StartPts90k)) > 0)
                    { reasons.Add("Menu subpicture timing is missing or starts after the highlight interval."); continue; }
                    string navKey = NavReader.HighlightKey(nav);
                    if (!keys.Add($"{pgc.Number}/{cell.Number}/{stream}/{palette}/{navKey}")) continue;
                    if (keys.Count > 64) throw new InvalidDataException("Menu exceeds 64 highlight variants.");
                    try
                    {
                        var atlas = Render(decoded.Bitmap, nav, palette, video, token);
                        pixels += (long)atlas.Width * atlas.Height;
                        if (pixels > 32 * 1024 * 1024) throw new InvalidDataException("Menu exceeds highlight pixel budget.");
                        string name = $"{asset.Id}-highlights-{asset.HighlightSheets.Count + 1}.png";
                        string path = Path.Combine(output, imageFolder, name);
                        written.Add(path);
                        HighlightPng.Write(path, atlas.Width, atlas.Height, atlas.Pixels, token);
                        asset.HighlightSheets.Add(new(imageFolder + "/" + name, atlas.Width, atlas.Height, video.Width, video.Height,
                            pgc.Number, cell.Number, stream, palette, navKey, atlas.Sprites));
                    }
                    catch (InvalidDataException e) { reasons.Add(e.Message); }
                }
            }
            if (asset.HighlightSheets.Count == 0 && reasons.Count == 0) reasons.Add("No mapped menu subpicture.");
            foreach (string reason in reasons) Fallback(reason);
            progress($"Menu highlights {asset.Id}: {asset.HighlightSheets.Count} sheets");
        }
        catch (Exception e) when (e is IOException or InvalidDataException or UnauthorizedAccessException or FormatException or OverflowException)
        {
            asset.HighlightSheets.Clear();
            foreach (string path in written) if (File.Exists(path)) File.Delete(path);
            Fallback(e.Message);
        }
        void Fallback(string reason)
        {
            string message = "Rectangle highlight fallback: " + reason;
            asset.Warnings.Add(message); progress($"Menu highlights {asset.Id}: {message}");
        }
    }

    public static string Palette(IEnumerable<string> colors)
    {
        return DvdPalette.Format(colors.Select(word => uint.Parse(word, NumberStyles.HexNumber, CultureInfo.InvariantCulture)).ToArray());
    }

    internal sealed record Atlas(int Width, int Height, byte[] Pixels, List<HighlightSprite> Sprites);
    internal static Atlas Render(DvdSubpictureDecoder.Bitmap bitmap, NavigationSnapshot nav, string palette, VideoInfo video, CancellationToken token)
    {
        uint[] colors = palette.Split(',').Select(c => uint.Parse(c, NumberStyles.HexNumber, CultureInfo.InvariantCulture)).ToArray();
        var tiles = new List<(HighlightSprite Sprite, byte[] Pixels)>();
        long tilePixels = 0;
        // Match the session's existing group-1/source-raster presentation. Other
        // display-mode groups must not be mixed with its rectangles.
        foreach (var button in nav.Buttons.Where(b => b.Group == 1))
        {
            if (button.ColorIndex is < 1 or > 3) continue; // no authored highlight table for this button
            if (button.Width <= 0 || button.Height <= 0 || button.X < 0 || button.Y < 0
                || button.X + button.Width > video.Width || button.Y + button.Height > video.Height)
                throw new InvalidDataException("Button extends outside menu raster.");
            for (int state = 0; state < 2; state++)
            {
                token.ThrowIfCancellationRequested();
                int colorIndex = (button.ColorIndex - 1) * 2 + state;
                if (colorIndex >= nav.HighlightColors.Count) throw new InvalidDataException("Missing button highlight colors.");
                uint word = uint.Parse(nav.HighlightColors[colorIndex], NumberStyles.HexNumber, CultureInfo.InvariantCulture);
                tilePixels += (long)button.Width * button.Height;
                if (tilePixels > 2048 * 2048) throw new InvalidDataException("Button artwork exceeds texture pixel budget.");
                byte[] rgba = new byte[button.Width * button.Height * 4]; bool visible = false;
                for (int y = 0; y < button.Height; y++)
                {
                    token.ThrowIfCancellationRequested();
                    for (int x = 0; x < button.Width; x++)
                    {
                        int sx = button.X + x - bitmap.Bounds.X, sy = button.Y + y - bitmap.Bounds.Y;
                        if (sx < 0 || sy < 0 || sx >= bitmap.Bounds.Width || sy >= bitmap.Bounds.Height) continue;
                        int pixel = bitmap.Pixels[sy * bitmap.Bounds.Width + sx];
                        uint color = colors[(word >> (16 + pixel * 4)) & 15];
                        int alpha = (int)((word >> (pixel * 4)) & 15) * 17, index = (y * button.Width + x) * 4;
                        rgba[index] = (byte)(color >> 16); rgba[index + 1] = (byte)(color >> 8); rgba[index + 2] = (byte)color; rgba[index + 3] = (byte)alpha;
                        visible |= alpha != 0;
                    }
                }
                if (!visible) continue; // keep rectangle fallback for invisible or unsupported individual buttons
                var dest = new HighlightRect(button.X, button.Y, button.Width, button.Height);
                tiles.Add((new(button.Number, state == 0 ? "selected" : "activated", dest, dest), rgba));
            }
        }
        if (tiles.Count == 0) throw new InvalidDataException("No visible button highlights.");
        const int max = 2048, gutter = 2;
        int xPos = gutter, yPos = gutter, rowHeight = 0, width = 0;
        var sprites = new List<HighlightSprite>();
        foreach (var (sprite, _) in tiles)
        {
            int w = sprite.Destination.Width, h = sprite.Destination.Height;
            if (xPos + w + gutter > max) { xPos = gutter; yPos += rowHeight + gutter * 2; rowHeight = 0; }
            if (yPos + h + gutter > max) throw new InvalidDataException("Menu highlight sheet exceeds 2048px texture limit.");
            sprites.Add(sprite with { Source = new(xPos, yPos, w, h) });
            width = Math.Max(width, xPos + w + gutter); xPos += w + gutter * 2; rowHeight = Math.Max(rowHeight, h);
        }
        int height = yPos + rowHeight + gutter;
        byte[] sheet = new byte[width * height * 4];
        for (int i = 0; i < tiles.Count; i++)
        {
            token.ThrowIfCancellationRequested(); var rect = sprites[i].Source;
            for (int y = 0; y < rect.Height; y++)
                tiles[i].Pixels.AsSpan(y * rect.Width * 4, rect.Width * 4).CopyTo(sheet.AsSpan(((rect.Y + y) * width + rect.X) * 4));
        }
        return new(width, height, sheet, sprites);
    }
}
