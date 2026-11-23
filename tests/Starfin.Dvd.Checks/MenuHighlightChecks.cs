using System.Buffers.Binary;
using System.Text.Json;
using Starfin.Dvd;

static class MenuHighlightChecks
{
    public static void Run(Action<bool, string> check)
    {
        // 2x2 SPU, alternating fields; code 9 = two pixels of color 1.
        byte[] packet = [0, 30, 0, 6, 0x90, 0x90, 0, 0, 0, 6, 0,
            5, 0, 0, 1, 0, 0, 1, 6, 0, 4, 0, 5, 3, 0, 0, 4, 0, 0, 255];
        var bitmap = DecodeStaticSubpicturesAndRejectDynamicControls(check, packet);
        AssembleSubpicturesAcrossPesBoundaries(check, packet);
        var nav = RenderPaletteAndAlphaIntoAtlas(check, bitmap);
        ExportStaticVariantsAndRejectLateArtwork(check, packet, nav);
    }

    private static DvdSubpictureDecoder.Bitmap DecodeStaticSubpicturesAndRejectDynamicControls(Action<bool, string> check, byte[] packet)
    {
        void Reject(byte[] bytes, string reason)
        {
            try { DvdSubpictureDecoder.Decode(bytes); throw new Exception("Accepted " + reason); }
            catch (InvalidDataException) { check(true, reason); }
        }
        var bitmap = DvdSubpictureDecoder.Decode(packet);
        check(bitmap.Bounds == new HighlightRect(0, 0, 2, 2) && bitmap.Pixels.SequenceEqual(new byte[] { 1, 1, 1, 1 }), "SPU even/odd RLE fields");
        var bad = packet.ToArray(); bad[4] = 0xd0; Reject(bad, "SPU row overflow rejected");
        bad = packet.ToArray(); bad[7] = 1; Reject(bad, "Timed SPU rejected");
        bad = packet.ToArray(); bad[10] = 7; Reject(bad, "Regional color control rejected");
        bad = packet.ToArray(); bad[29] = 2; Reject(bad, "Stop-display/dynamic controls rejected");
        var terminal = packet.Concat(new byte[] { 0x05, 0x24, 0, 30, 2, 255 }).ToArray();
        terminal[1] = 36; terminal[9] = 30;
        check(DvdSubpictureDecoder.Decode(terminal, cellSeconds: 15).Pixels.SequenceEqual(bitmap.Pixels), "Final-frame SPU stop preserves static looping mask");
        Reject(terminal, "Terminal stop without cell timing remains unsupported");
        try { DvdSubpictureDecoder.Decode(terminal, cellSeconds: 30); throw new Exception("Early stop accepted"); }
        catch (InvalidDataException) { check(true, "Mid-cell stop still falls back"); }
        for (int size = 0; size < packet.Length; size++) Reject(packet[..size], "Truncated SPU " + size);
        using var cancelled = new CancellationTokenSource(); cancelled.Cancel();
        try { DvdSubpictureDecoder.Decode(packet, cancelled.Token); throw new Exception("Cancellation ignored"); }
        catch (OperationCanceledException) { check(true, "SPU cancellation observed"); }

        return bitmap;
    }

    private static void AssembleSubpicturesAcrossPesBoundaries(Action<bool, string> check, byte[] packet)
    {
        var split = Pes(packet[..1]).Concat(Pes(packet[1..])).ToArray();
        check(DvdSubpictureDecoder.Read(new MemoryStream(split), default)[0].Bitmap != null, "SPU assembly crosses PES and size-header boundaries");
        var repeated = Pes(packet).Concat(Pes(packet)).ToArray();
        check(DvdSubpictureDecoder.Read(new MemoryStream(repeated), default)[0].Bitmap != null, "Repeated static subpictures accepted");
        var bad = packet.ToArray(); bad[4] = 0xa0;
        check(DvdSubpictureDecoder.Read(new MemoryStream(Pes(packet).Concat(Pes(bad)).ToArray()), default)[0].Bitmap == null, "Changing bitmap falls back");
        check(DvdSubpictureDecoder.Read(new MemoryStream(Pes(packet[..10])), default)[0].Bitmap == null, "Incomplete SPU falls back");
    }

    private static NavigationSnapshot RenderPaletteAndAlphaIntoAtlas(Action<bool, string> check, DvdSubpictureDecoder.Bitmap bitmap)
    {
        var nav = new NavigationSnapshot(0, 1, 0, uint.MaxValue, 1, "1000", 0, 0, 0,
            ["001000F0", "00200080"], [new(1, 1, 0, 0, 2, 2, 1, 1, 1, 1, false, 1, "")]);
        string palette = string.Join(',', new[] { "000000", "ff0000", "00ff00" }.Concat(Enumerable.Repeat("000000", 13)));
        var atlas = MenuHighlightExtractor.Render(bitmap, nav, palette, new("NTSC", "4:3", 720, 480), default);
        check(atlas.Sprites.Count == 2, "Selected and activated sprites emitted");
        var selected = atlas.Sprites[0].Source; int offset = (selected.Y * atlas.Width + selected.X) * 4;
        check(atlas.Pixels[offset] == 255 && atlas.Pixels[offset + 3] == 255, "Selected PCI palette and alpha applied");
        var activated = atlas.Sprites[1].Source; offset = (activated.Y * atlas.Width + activated.X) * 4;
        check(atlas.Pixels[offset + 1] == 255 && atlas.Pixels[offset + 3] == 136, "Activated palette and partial alpha applied");
        check(atlas.Pixels.Take(8).All(b => b == 0), "Atlas has transparent gutters");
        check(NavReader.HighlightKey(nav) == NavReader.HighlightKey(nav with { Sector = 100, StartPts90k = 123 }), "Navigation signature stable across loop timestamps");
        check(NavReader.HighlightKey(nav) != NavReader.HighlightKey(nav with { HighlightColors = ["001000FF", "00200080"] }), "Palette changes invalidate highlight signature");
        return nav;
    }

    private static void ExportStaticVariantsAndRejectLateArtwork(Action<bool, string> check, byte[] packet, NavigationSnapshot nav)
    {
        string root = Path.GetFullPath(Path.Combine("artifacts", "highlight-fixture-" + Guid.NewGuid().ToString("N")));
        Directory.CreateDirectory(Path.Combine(root, "images"));
        // Add a zero PTS to a PES carrying the complete static packet.
        byte[] timed = new byte[2048]; timed[2] = 1; timed[3] = 0xbd;
        BinaryPrimitives.WriteUInt16BigEndian(timed.AsSpan(4), (ushort)(9 + packet.Length));
        timed[6] = 0x80; timed[7] = 0x80; timed[8] = 5;
        timed[9] = 0x21; timed[11] = 1; timed[13] = 1; timed[14] = 0x20;
        packet.CopyTo(timed, 15); int padding = 15 + packet.Length;
        timed[padding + 2] = 1; timed[padding + 3] = 0xbe;
        BinaryPrimitives.WriteUInt16BigEndian(timed.AsSpan(padding + 4), (ushort)(2048 - padding - 6));
        string vob = Path.Combine(root, "menu.vob"); File.WriteAllBytes(vob, timed);
        var menuAsset = new MenuAsset { Id = "menu-fixture", TitleSet = 0, SourceFile = "VIDEO_TS.VOB", FirstSector = 0, LastSector = 0, Seconds = 15, Navigation = [nav] };
        Pgc Context(int number) => new() { Number = number, PaletteYCrCb = Enumerable.Repeat("00EA8080", 16).ToList(),
            Cells = [new(number, 15, 0, 0, 1, 1, 0, 0, 0, 0)], SubtitleMappings = [new(1, "80000000")] };
        var manifest = new DiscManifest { SourceFileName = "fixture", IfoSha256 = "", VolumeLabel = "", MenuAssets = [menuAsset],
            VideoManagerMenuVideo = new("NTSC", "4:3", 720, 480), VideoManagerMenus = [new("en", 0, [Context(1), Context(2)])] };
        MenuHighlightExtractor.Export(manifest, menuAsset, vob, root, "images", _ => { }, default);
        check(menuAsset.HighlightSheets.Count == 2 && menuAsset.HighlightSheets.Select(s => s.Pgc).Distinct().Count() == 2,
            "VMGM shared cell produces separate PGC/cell variants");
        check(menuAsset.HighlightSheets.All(s => File.Exists(Path.Combine(root, s.Path))), "Generated sheets persisted with manifest paths");
        // Same bitmap but a delayed first PES cannot be presented as immediate artwork.
        timed[12] = 2; File.WriteAllBytes(vob, timed);
        MenuHighlightExtractor.Export(manifest, menuAsset, vob, root, "images", _ => { }, default);
        check(menuAsset.HighlightSheets.Count == 0 && menuAsset.Warnings.Any(w => w.Contains("timing")), "Late SPU falls back without failing menu media");

        ExportFailuresPreserveMenuMedia(check, root, vob, timed, manifest, menuAsset, Context);
    }

    private static void ExportFailuresPreserveMenuMedia(Action<bool, string> check, string root, string vob, byte[] timed, DiscManifest manifest, MenuAsset menuAsset, Func<int, Pgc> Context)
    {
        string fallbackRoot = Path.Combine(root, "fallback");
        Directory.CreateDirectory(Path.Combine(fallbackRoot, "images"));
        string background = Path.Combine(fallbackRoot, "images", "menu.jpg");
        string video = Path.Combine(fallbackRoot, "menu.mp4");
        File.WriteAllBytes(background, [1, 2, 3]); File.WriteAllBytes(video, [4, 5, 6]);
        menuAsset.Image = "images/menu.jpg"; menuAsset.PreviewVideo = "menu.mp4";
        var messages = new List<string>();
        File.WriteAllBytes(vob, new byte[2048]);
        menuAsset.Warnings.Clear();
        MenuHighlightExtractor.Export(manifest, menuAsset, vob, fallbackRoot, "images", messages.Add, default);
        check(menuAsset.HighlightSheets.Count == 0
            && menuAsset.Warnings.Any(w => w.Contains("Invalid menu MPEG packet boundary"))
            && messages.Any(m => m.Contains("Rectangle highlight fallback")),
            "Malformed MPEG packets use rectangle fallback without throwing");

        timed[12] = 0; File.WriteAllBytes(vob, timed);
        manifest.VideoManagerMenus.Clear();
        manifest.VideoManagerMenus.Add(new("en", 0, Enumerable.Range(1, 65).Select(Context).ToList()));
        menuAsset.Warnings.Clear(); messages.Clear();
        MenuHighlightExtractor.Export(manifest, menuAsset, vob, fallbackRoot, "images", messages.Add, default);
        check(menuAsset.HighlightSheets.Count == 0
            && menuAsset.Warnings.Any(w => w.Contains("64 highlight variants"))
            && messages.Any(m => m.Contains("Rectangle highlight fallback"))
            && !Directory.EnumerateFiles(fallbackRoot, "*.png", SearchOption.AllDirectories).Any(),
            "Variant overflow clears descriptors and removes previously written PNGs");
        check(menuAsset.Image == "images/menu.jpg" && menuAsset.PreviewVideo == "menu.mp4"
            && File.ReadAllBytes(background).SequenceEqual(new byte[] { 1, 2, 3 })
            && File.ReadAllBytes(video).SequenceEqual(new byte[] { 4, 5, 6 }),
            "Highlight fallback preserves existing menu media and descriptors");
        menuAsset.Warnings.Clear(); messages.Clear();
        try
        {
            MenuHighlightExtractor.Export(manifest, menuAsset, vob, fallbackRoot, "images", messages.Add, new CancellationToken(true));
            throw new Exception("Highlight export ignored cancellation");
        }
        catch (OperationCanceledException)
        {
            check(menuAsset.Warnings.Count == 0 && messages.Count == 0,
                "Highlight export propagates cancellation without rectangle fallback");
        }
    }

    private static byte[] Pes(byte[] payload)
    {
        byte[] block = new byte[2048];
        block[2] = 1; block[3] = 0xbd;
        BinaryPrimitives.WriteUInt16BigEndian(block.AsSpan(4), (ushort)(4 + payload.Length));
        block[6] = 0x80; block[9] = 0x20; payload.CopyTo(block, 10);
        int end = 10 + payload.Length; block[end + 2] = 1; block[end + 3] = 0xbe;
        BinaryPrimitives.WriteUInt16BigEndian(block.AsSpan(end + 4), (ushort)(2048 - end - 6));
        return block;
    }

    public static async Task Scan(string[] args)
    {
        string iso = Path.GetFullPath(args[1]), helper = Path.GetFullPath(args[2]), output = Path.GetFullPath(args[3]);
        Directory.CreateDirectory(output); Directory.CreateDirectory(Path.Combine(output, "images"));
        string scratch = Path.Combine(output, "scratch");
        using var timeout = new CancellationTokenSource(TimeSpan.FromMinutes(20));
        using var inspector = new DiscInspector(iso);
        var manifest = inspector.Inspect(cancellationToken: timeout.Token);
        await using var extraction = new NativeMenuExtraction(helper, iso, scratch);
        if (args.Length == 5)
        {
            int failures = await MenuAssetProcessor.ExportAsync(inspector, manifest, output, scratch, args[4], Console.WriteLine, timeout.Token, extraction.ExtractAsync);
            if (failures != 0) throw new Exception("Menu media failures: " + failures);
        }
        else
            foreach (var asset in MenuAssetSelection.Select(manifest))
            {
                string vob = Path.Combine(scratch, asset.Id + ".vob");
                await extraction.ExtractAsync(asset, vob, timeout.Token);
                try { MenuHighlightExtractor.Export(manifest, asset, vob, output, "images", Console.WriteLine, timeout.Token); }
                finally { File.Delete(vob); }
            }
        var options = new JsonSerializerOptions(JsonSerializerDefaults.Web) { WriteIndented = true };
        File.WriteAllText(Path.Combine(output, "disc.json"), JsonSerializer.Serialize(manifest, options));
        Console.WriteLine($"RESULT {manifest.MenuAssets.Count(a => a.Navigation.Count > 0)} interactive menus; {manifest.MenuAssets.Count(a => a.HighlightSheets.Count > 0)} with sheets; {manifest.MenuAssets.Sum(a => a.HighlightSheets.Count)} variants");
    }
}
