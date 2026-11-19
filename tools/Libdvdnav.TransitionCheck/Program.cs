using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text.Json;

// Exercises the production transition probe against real libdvdnav VMs, without
// encoding, running Jellyfin, modifying ISOs, or changing installed library data.
foreach (string iso in Directory.EnumerateFiles(args[0], "*.iso", SearchOption.AllDirectories))
{
    using var config = JsonDocument.Parse(JsonSerializer.Serialize(new { iso, ffmpeg = "unused", output = "unused" }));
    using var engine = new DvdEngine(config.RootElement);
    engine.CheckTransitions(Path.GetFileName(iso));
}

sealed partial class DvdEngine
{
    internal void CheckTransitions(string name)
    {
        if (!FindOpeningMenu(default) || pending is not Point first) throw new Exception("No opening menu: " + name);
        pending = null;
        var queue = new Queue<(nint Handle, Point Menu, int Depth)>();
        nint Copy(nint source) { Check(Native.dvdnav_dup(out nint h, source)); return h; }
        queue.Enqueue((Copy(handle), first, 0));
        var seen = new HashSet<(int, int, uint)>();
        int actions = 0, skipped = 0, fallback = 0, titles = 0;
        try
        {
            while (queue.Count > 0 && actions < 60)
            {
                var item = queue.Dequeue();
                try
                {
                    if (!seen.Add((item.Menu.Vts, item.Menu.Pgc, item.Menu.Sector))) continue;
                    foreach (var button in item.Menu.Navigation!.Buttons.Where(b => b.Group == 1))
                    {
                        if (actions >= 60) break;
                        actions++;
                        if (handle != owner) Native.dvdnav_free_dup(handle);
                        handle = Copy(item.Handle);
                        (vts, domain, cell) = (item.Menu.Vts, item.Menu.Domain, item.Menu.Cell);
                        subpicturePalette = item.Menu.Palette;
                        eventCount = 0; eventWatch.Restart();
                        Check(Native.dvdnav_button_select_and_activate(handle, Native.dvdnav_get_current_nav_pci(handle), button.Number));
                        Point? candidate = NextNav();
                        if (candidate is null) continue;
                        nint baseline = Copy(handle);
                        var originalIdentity = Identity();
                        try
                        {
                            Point actual = SkipMenuTransition(candidate, default);
                            bool changed = !ReferenceEquals(actual, candidate);
                            if (changed) skipped++; else if (candidate.Navigation is null && InMenuDomain()) fallback++;
                            var actualIdentity = Identity();
                            nint result = handle;
                            var resultPosition = (vts, domain, cell);
                            string? resultPalette = subpicturePalette;
                            string expectedPayload;
                            try
                            {
                            handle = baseline;
                            (vts, domain, cell) = (candidate.Vts, candidate.Domain, candidate.Cell);
                            subpicturePalette = candidate.Palette;
                            eventCount = 0; eventWatch.Restart();
                            Point? expected = changed ? WalkToDestination() : candidate;
                            if (expected is null || expected.Vts != actual.Vts || expected.Domain != actual.Domain
                                || expected.Pgc != actual.Pgc || expected.Sector != actual.Sector || expected.Palette != actual.Palette || Identity() != actualIdentity)
                                throw new Exception($"VM destination mismatch: {name}, button {button.Number}");
                            if (!changed && Identity() != originalIdentity) throw new Exception("Fallback altered VM state");
                            nint expectedCopy = Copy(handle);
                            try { handle = expectedCopy; expectedPayload = PayloadHash(); }
                            finally { handle = baseline; Native.dvdnav_free_dup(expectedCopy); }
                            }
                            finally { handle = result; (vts, domain, cell) = resultPosition; subpicturePalette = resultPalette; }
                            nint verify = Copy(handle);
                            try { handle = verify; if (PayloadHash() != expectedPayload) throw new Exception("Destination payload mismatch"); }
                            finally { handle = result; Native.dvdnav_free_dup(verify); }
                            if (actual.Domain == 2) titles++;
                            else if (actual.Navigation is not null && actual.Navigation.ForcedActivate == 0 && item.Depth < 2)
                                queue.Enqueue((Copy(handle), actual, item.Depth + 1));
                        }
                        finally { Native.dvdnav_free_dup(baseline); }
                    }
                }
                finally { Native.dvdnav_free_dup(item.Handle); }
            }
        }
        finally { foreach (var item in queue) Native.dvdnav_free_dup(item.Handle); }
        Console.WriteLine(JsonSerializer.Serialize(new { name, actions, skipped, fallback, titles, menus = seen.Count }));
    }
    private string Identity()
    {
        Native.dvdnav_current_title_program(handle, out int title, out int pgc, out int program);
        Native.dvdnav_get_current_highlight(handle, out int button);
        return $"{title}/{pgc}/{program}/{button}/{Native.dvdnav_get_active_audio_stream(handle)}/{Native.dvdnav_get_active_spu_stream(handle)}";
    }
    private Point? NextNav()
    {
        for (int i = 0; i < 10000; i++)
        {
            var point = Read();
            if (point.Event == 7) return point;
            if (point.Event is 2 or 8) return null;
            if (point.Event == 13) Check(Native.dvdnav_wait_skip(handle));
        }
        return null;
    }
    private Point? WalkToDestination()
    {
        for (int i = 0; i < 99000; i++)
        {
            var point = Read();
            if (point.Event == 8) return null;
            if (point.Event == 2) Check(Native.dvdnav_still_skip(handle));
            if (point.Event == 13) Check(Native.dvdnav_wait_skip(handle));
            if (point.Event == 7 && (point.Domain == 2 || point.Navigation is not null)) return point;
        }
        return null;
    }
    private string PayloadHash()
    {
        byte[] block = new byte[2048];
        using var bytes = new MemoryStream();
        for (int i = 0; i < 64; i++)
        {
            Check(Native.dvdnav_get_next_block(handle, block, out int ev, out int length));
            if (ev is 2 or 8 or 13) break;
            if (ev is 0 or 7) bytes.Write(block, 0, length);
        }
        return Convert.ToHexString(SHA256.HashData(bytes.ToArray()));
    }
}
