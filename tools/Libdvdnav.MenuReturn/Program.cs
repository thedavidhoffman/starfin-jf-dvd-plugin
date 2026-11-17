using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text.Json;
using Starfin.Dvd;

// Isolated native experiment. No plugin, production data, HLS or API changes.
Native.SetDllDirectory(Path.GetFullPath(args[0]));
var results = new List<object>();
int failures = 0;
foreach (string iso in Directory.EnumerateFiles(args[1], "*.iso", SearchOption.AllDirectories))
{
    nint owner = 0;
    var queue = new Queue<(nint Handle, Screen Menu, string Path, int Depth)>();
    var seen = new HashSet<string>();
    int attempts = 0;
    try
    {
        Check(Native.dvdnav_open(out owner, iso), owner);
        Check(Native.dvdnav_set_readahead_flag(owner, 0), owner);
        Check(Native.dvdnav_set_region_mask(owner, 1), owner);
        Check(Native.dvdnav_menu_language_select(owner, "en"), owner);
        Check(Native.dvdnav_audio_language_select(owner, "en"), owner);
        Check(Native.dvdnav_spu_language_select(owner, "en"), owner);
        Screen first = Walk(owner, true);
        queue.Enqueue((Copy(owner), first, "opening", 0));
        while (queue.Count > 0 && attempts < 45)
        {
            var entry = queue.Dequeue();
            try
            {
                string key = JsonSerializer.Serialize(entry.Menu.Identity);
                if (!seen.Add(key)) continue;
                foreach (int button in entry.Menu.Buttons)
                {
                    if (attempts >= 45) break;
                    attempts++;
                    nint checkpoint = Copy(entry.Handle);
                    try
                    {
                        Check(Extra.dvdnav_button_select(checkpoint, Native.dvdnav_get_current_nav_pci(checkpoint), button), checkpoint);
                        var saved = Identity(checkpoint);
                        string? expected = null;
                        var cycles = new List<object>();
                        for (int cycle = 0; cycle < 3; cycle++)
                        {
                            nint active = Copy(checkpoint);
                            try
                            {
                                if (Identity(active) != saved) throw new Exception("Restored menu identity/selection/streams differ.");
                                Check(Native.dvdnav_button_select_and_activate(active, Native.dvdnav_get_current_nav_pci(active), button), active);
                                Screen target = Walk(active, false);
                                string mediaHash = target.IsTitle ? ReadContent(active) : "menu";
                                string observed = JsonSerializer.Serialize(new { target.Identity, mediaHash });
                                if (expected != null && expected != observed) throw new Exception("Repeated activation differs in destination or media bytes.");
                                expected = observed;
                                cycles.Add(new { cycle, restored = saved, target = target.Identity, mediaHash });
                                if (cycle == 0 && !target.IsTitle && entry.Depth < 3)
                                    queue.Enqueue((Copy(active), target, entry.Path + "/" + button, entry.Depth + 1));
                                // Discover a menu after initial language choices, preserving
                                // their registers. This is generic Root/Title fallback, not
                                // a title-specific path or part of checkpoint restoration.
                                if (cycle == 0 && target.IsTitle && entry.Depth == 0)
                                {
                                    nint probe = Copy(active);
                                    try
                                    {
                                        int status = Native.dvdnav_menu_call(probe, 3);
                                        if (status != 1) status = Native.dvdnav_menu_call(probe, 2);
                                        Check(status, probe);
                                        Screen afterChoice = Walk(probe, true);
                                        queue.Enqueue((Copy(probe), afterChoice, entry.Path + "/" + button + "/root", 1));
                                    }
                                    catch (Exception e) { results.Add(new { iso, path = entry.Path + "/" + button + "/root", outcome = "root-probe-unavailable", error = e.Message }); }
                                    finally { Extra.dvdnav_free_dup(probe); }
                                }
                            }
                            finally { Extra.dvdnav_free_dup(active); }
                        }
                        results.Add(new { iso, path = entry.Path + "/" + button, outcome = "pass", cycles });
                    }
                    catch (Exception e) { failures++; results.Add(new { iso, path = entry.Path + "/" + button, outcome = "failed-or-inconclusive", error = e.Message }); }
                    finally { Extra.dvdnav_free_dup(checkpoint); }
                }
            }
            finally { Extra.dvdnav_free_dup(entry.Handle); }
        }
        Console.WriteLine($"{Path.GetFileName(iso)}: {attempts} button paths; {seen.Count} menu states");
    }
    catch (Exception e) { failures++; results.Add(new { iso, outcome = "startup-failed", error = e.Message }); }
    finally
    {
        while (queue.TryDequeue(out var entry)) Extra.dvdnav_free_dup(entry.Handle);
        if (owner != 0) Native.dvdnav_close(owner);
    }
    File.WriteAllText(args[2], JsonSerializer.Serialize(new { failures, results }, new JsonSerializerOptions { WriteIndented = true }));
}
Console.WriteLine($"Complete: {results.Count} paths, {failures} failed/inconclusive. Report: {args[2]}");
return failures == 0 ? 0 : 1;

static void Check(int status, nint h)
{ if (status != 1) throw new IOException(Marshal.PtrToStringUTF8(Native.dvdnav_err_to_string(h))); }
static nint Copy(nint h) { Check(Extra.dvdnav_dup(out nint copy, h), h); return copy; }
static MenuIdentity Identity(nint h)
{
    Native.dvdnav_current_title_program(h, out int title, out int pgc, out int program);
    Native.dvdnav_current_title_info(h, out _, out int part);
    Native.dvdnav_get_current_highlight(h, out int selected);
    return new(Native.dvdnav_is_domain_vts(h) != 0, title, pgc, program, part,
        Marshal.ReadInt32(Native.dvdnav_get_current_nav_pci(h)), selected,
        Native.dvdnav_get_active_audio_stream(h), Native.dvdnav_get_active_spu_stream(h));
}
static Screen Walk(nint h, bool opening)
{
    byte[] buffer = new byte[2048];
    var clock = Stopwatch.StartNew();
    for (int i = 0; i < 2_000_000 && clock.Elapsed.TotalSeconds < 20; i++)
    {
        Check(Native.dvdnav_get_next_block(h, buffer, out int ev, out _), h);
        if (ev == 8) throw new Exception("Authored stop before menu/content.");
        // This reader experiment has no renderer or buffered playback.
        if (ev == 13) Check(Native.dvdnav_wait_skip(h), h);
        if (ev == 2) Check(Native.dvdnav_still_skip(h), h);
        if (ev != 7) continue;
        bool title = Native.dvdnav_is_domain_vts(h) != 0;
        if (title && !opening) return new(true, Identity(h), []);
        if (title) continue;
        var nav = NavReader.ParseSector(buffer, unchecked((uint)Marshal.ReadInt32(Native.dvdnav_get_current_nav_pci(h))));
        if (nav != null && nav.ForcedActivate == 0)
            return new(false, Identity(h), nav.Buttons.Where(b => b.Group == 1).Select(b => b.Number).ToArray());
    }
    throw new Exception("Bounded traversal exhausted.");
}
static string ReadContent(nint h)
{
    // Read ahead after entering content, then discard this active VM and restore.
    using var bytes = new MemoryStream();
    byte[] buffer = new byte[2048];
    for (int i = 0; i < 2048; i++)
    {
        Check(Native.dvdnav_get_next_block(h, buffer, out int ev, out int length), h);
        if (ev is 2 or 8 or 13) break;
        if (ev == 0) bytes.Write(buffer, 0, length);
    }
    if (bytes.Length == 0) throw new Exception("No content blocks read after activation.");
    return Convert.ToHexString(SHA256.HashData(bytes.ToArray()));
}
sealed record MenuIdentity(bool TitleDomain, int Title, int Pgc, int Program, int Chapter, int Sector, int Button, int Audio, int Subtitle);
sealed record Screen(bool IsTitle, MenuIdentity Identity, int[] Buttons);
static class Extra
{
    const string Dll = "libdvdnav-4.dll";
    [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)] public static extern int dvdnav_dup(out nint copy, nint source);
    [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)] public static extern int dvdnav_free_dup(nint h);
    [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)] public static extern int dvdnav_button_select(nint h, nint pci, int button);
}
