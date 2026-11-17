using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text.Json;
using Starfin.Dvd;

if (args.Length < 4)
{
    Console.Error.WriteLine("Usage: Libdvdnav.Experiment <native-dir> <iso> <manifest.json> <output-dir> [--through-content] [--root-after-content] [button paths: 1 2 3 1,1]");
    return 2;
}
if (!OperatingSystem.IsWindows() || !Environment.Is64BitProcess) throw new PlatformNotSupportedException("Windows x64 experiment.");
if (!Native.SetDllDirectory(Path.GetFullPath(args[0]))) throw new InvalidOperationException("Cannot configure native DLL directory.");
using var manifest = JsonDocument.Parse(File.ReadAllText(args[2]));
Directory.CreateDirectory(args[3]);
bool throughContent = args.Contains("--through-content");
bool rootAfterContent = args.Contains("--root-after-content");
var paths = args.Skip(4).Where(a => !a.StartsWith("--")).ToArray();
if (paths.Length == 0) paths = ["", "1", "2", "3"];
int exitCode = 0;
foreach (var path in paths)
{
    var buttons = path.Length == 0 ? [] : path.Split(',').Select(int.Parse).ToArray();
    using var session = new Session(args[1], manifest.RootElement.GetProperty("disc"));
    var result = session.Run(buttons, throughContent, rootAfterContent);
    var name = buttons.Length == 0 ? "startup" : "buttons-" + string.Join('-', buttons);
    File.WriteAllText(Path.Combine(args[3], name + ".json"), JsonSerializer.Serialize(result, new JsonSerializerOptions { WriteIndented = true }));
    Console.WriteLine($"{name}: {result.Outcome}; {result.ElapsedMs} ms; {result.Events} events");
    if (result.Outcome == "error") exitCode = 1;
}
return exitCode;

sealed record RunResult(string Version, int[] Buttons, bool ThroughContent, bool RootAfterContent,
    string Outcome, long ElapsedMs, int Events, string[] LoadedDvdModules, List<object> Trace);

sealed class Session : IDisposable
{
    private nint handle;
    private readonly JsonElement disc;
    private int vts = -1, domain = -1, cell = -1;
    private readonly List<object> trace = [];
    public Session(string iso, JsonElement disc)
    {
        this.disc = disc;
        try
        {
            Check(Native.dvdnav_open(out handle, iso));
            Check(Native.dvdnav_set_readahead_flag(handle, 0));
            Check(Native.dvdnav_set_region_mask(handle, 1));
            Check(Native.dvdnav_menu_language_select(handle, "en"));
            Check(Native.dvdnav_audio_language_select(handle, "en"));
            Check(Native.dvdnav_spu_language_select(handle, "en"));
        }
        catch { Dispose(); throw; }
    }
    private void Check(int status)
    {
        if (status != 1) throw new InvalidOperationException(handle == 0 ? "dvdnav_open failed" : Marshal.PtrToStringUTF8(Native.dvdnav_err_to_string(handle)));
    }
    public RunResult Run(int[] buttons, bool throughContent, bool rootAfterContent)
    {
        var watch = Stopwatch.StartNew();
        var buffer = new byte[2048];
        int count = 0, nextButton = 0;
        bool foundMenu = false;
        string? lastContent = null;
        bool rootRequested = false;
        bool continuationMenuReached = false;
        string outcome = "event-limit";
        try
        {
            while (count < 100_000)
            {
                if (watch.Elapsed.TotalSeconds >= 60) { outcome = "time-limit"; break; }
                count++;
                Check(Native.dvdnav_get_next_block(handle, buffer, out int ev, out int len));
                if (ev == 5)
                {
                    vts = BitConverter.ToInt32(buffer, 8); domain = BitConverter.ToInt32(buffer, 12);
                    trace.Add(new { kind = "domain", vts, domain });
                }
                else if (ev == 6)
                {
                    cell = BitConverter.ToInt32(buffer, 0);
                    trace.Add(new { kind = "cell", vts, domain, cell, program = BitConverter.ToInt32(buffer, 4) });
                }
                else if (ev is 3 or 4)
                    // Some libdvdnav builds leave SPU 'logical' uninitialized. Record physical fields only.
                    trace.Add(new { kind = "stream", ev, physical = Enumerable.Range(0, ev == 3 ? 3 : 1).Select(i => BitConverter.ToInt32(buffer, i * 4)).ToArray() });
                else if (ev == 13)
                {
                    trace.Add(new { kind = "wait", disposition = "acknowledged; experiment has no decoder buffers" });
                    Check(Native.dvdnav_wait_skip(handle));
                }
                else if (ev == 2)
                {
                    int seconds = BitConverter.ToInt32(buffer, 0);
                    trace.Add(new { kind = "still", seconds });
                    if (seconds == 255) { outcome = "indefinite-still-without-detected-menu"; break; }
                    if (watch.Elapsed.TotalSeconds + seconds >= 60) { outcome = "time-limit-before-still-completes"; break; }
                    // Honor actual timed stills; they are not menu endpoints.
                    for (int s = 0; s < seconds; s++) Thread.Sleep(1000);
                    Check(Native.dvdnav_still_skip(handle));
                }
                else if (ev == 8) { outcome = "stop"; break; }
                else if (ev == 7)
                {
                    var pci = Native.dvdnav_get_current_nav_pci(handle);
                    // Public pci_t begins with host-endian pci_gi.nv_pck_lbn.
                    uint sector = unchecked((uint)Marshal.ReadInt32(pci));
                    Check(Native.dvdnav_current_title_program(handle, out int title, out int pgc, out int program));
                    Check(Native.dvdnav_current_title_info(handle, out _, out int part));
                    var nav = NavReader.ParseSector(buffer, sector);
                    if (Native.dvdnav_is_domain_vts(handle) != 0)
                    {
                        if (foundMenu)
                        {
                            string contentKey = $"{title}/{pgc}/{program}/{cell}";
                            if (lastContent != contentKey) trace.Add(new { kind = "play", title, part, vts, pgc, program, cell, sector,
                                audio = Native.dvdnav_get_active_audio_stream(handle), subtitle = Native.dvdnav_get_active_spu_stream(handle) });
                            lastContent = contentKey;
                            if (rootAfterContent && !rootRequested)
                            {
                                rootRequested = true;
                                trace.Add(new { kind = "menu-call", menu = "root", reason = "explicit experiment input; not automatic continuation" });
                                Check(Native.dvdnav_menu_call(handle, 3));
                                continue;
                            }
                            if (throughContent && !continuationMenuReached) continue;
                            outcome = nextButton == buttons.Length ? "play" : "play-before-requested-menu-path-completed";
                            break;
                        }
                        // Startup trailers/warnings are traversed as data, without decoding.
                        if (!trace.OfType<StartupTitle>().Any(t => t.Title == title)) trace.Add(new StartupTitle("startup-content", title));
                        continue;
                    }
                    if (nav == null) continue;
                    if (lastContent != null) continuationMenuReached = true;
                    foundMenu = true;
                    var matches = disc.GetProperty("menuAssets").EnumerateArray().Where(a =>
                        a.GetProperty("titleSet").GetInt32() == vts &&
                        a.GetProperty("firstSector").GetUInt32() <= sector && a.GetProperty("lastSector").GetUInt32() >= sector)
                        .Select(a => a.GetProperty("id").GetString()).ToArray();
                    Check(Native.dvdnav_get_current_highlight(handle, out int highlight));
                    trace.Add(new { kind = "menu", vts, domain, title, pgc, program, cell, sector, assets = matches, highlight,
                        audio = Native.dvdnav_get_active_audio_stream(handle), subtitle = Native.dvdnav_get_active_spu_stream(handle), navigation = nav });
                    if (nextButton == buttons.Length) { outcome = "menu"; break; }
                    int button = buttons[nextButton++];
                    if (!nav.Buttons.Any(b => b.Number == button)) throw new InvalidOperationException($"Button {button} not present.");
                    trace.Add(new { kind = "activate", button });
                    Check(Native.dvdnav_button_select_and_activate(handle, pci, button));
                }
            }
        }
        catch (Exception ex) { outcome = "error"; trace.Add(new { kind = "error", message = ex.ToString() }); }
        var modules = Process.GetCurrentProcess().Modules.Cast<ProcessModule>()
            .Where(m => m.ModuleName.StartsWith("libdvd", StringComparison.OrdinalIgnoreCase) || m.ModuleName.StartsWith("libwinpthread", StringComparison.OrdinalIgnoreCase))
            .Select(m => m.FileName).ToArray();
        return new(Marshal.PtrToStringUTF8(Native.dvdnav_version())!, buttons, throughContent, rootAfterContent,
            outcome, watch.ElapsedMilliseconds, count, modules, trace);
    }
    public void Dispose() { if (handle != 0) { Native.dvdnav_close(handle); handle = 0; } }
    private sealed record StartupTitle(string Kind, int Title);
}

