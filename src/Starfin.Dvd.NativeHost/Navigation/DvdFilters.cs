using System.Runtime.InteropServices;
using System.Text.Json;
using Starfin.Dvd;

sealed partial class DvdEngine
{
    private readonly object filterGate = new();
    private string selectedFilter = "none";
    private int streamDomain;
    private bool pauseAfterReady;

    private async Task SetFilter(JsonElement command)
    {
        Guid request = command.GetProperty("requestId").GetGuid();
        string id = command.GetProperty("filterId").GetString()!;
        void Reject(string reason) => Emit(new { signal = "filterResult", requestId = request, accepted = false, reason });
        if (!DvdFilterCatalog.Contains(id)) { Reject("invalid-filter"); return; }
        bool restart;
        lock (filterGate)
        {
            bool title = playback != Guid.Empty && streamDomain == 2 && state is "playing" or "preparingPlayback" or "awaitingCompletion";
            restart = title && selectedFilter != id;
            if (!restart)
            {
                selectedFilter = id;
                Emit(new { signal = "filterResult", requestId = request, accepted = true, filterId = id, restart = false });
                return;
            }
        }
        nint replacement = 0, replacementMenu = 0, menuCopy = 0;
        if (restart)
        {
            if (!command.TryGetProperty("playbackId", out var expected) || expected.ValueKind != JsonValueKind.String || expected.GetGuid() != playback)
            { Reject("stale-playback"); return; }
            if (!command.TryGetProperty("positionSeconds", out var position) || !position.TryGetDouble(out double seconds) || !double.IsFinite(seconds) || seconds < 0)
            { Reject("invalid-position"); return; }
            var bundle = SelectBookmark(playback, seconds);
            if (bundle is null) { Reject("filter-checkpoint-unavailable"); return; }
            // Validate independent VMs before touching the running reader or encoder.
            try
            {
                var callbacks = new Native.LogCallbacks { Log = Marshal.GetFunctionPointerForDelegate(logger) };
                if (Native.dvdnav_open2(out replacement, 0, ref callbacks, iso) != 1 ||
                    Native.starfin_checkpoint_restore(replacement, bundle.Native, bundle.Native.Length) != 1)
                    throw new IOException("Playback checkpoint cannot be restored.");
                Native.dvdnav_set_readahead_flag(replacement, 0);
                if (savedMenu is { } expectedMenu)
                {
                    if (bundle.Menu is not { } menu ||
                        Native.dvdnav_open2(out replacementMenu, 0, ref callbacks, iso) != 1 ||
                        Native.starfin_checkpoint_restore(replacementMenu, menu, menu.Length) != 1)
                        throw new IOException("Menu checkpoint cannot be restored.");
                    if (menuCheckpoint == 0 || Native.dvdnav_get_current_highlight(menuCheckpoint, out int selected) != 1)
                        throw new IOException("Menu checkpoint selection cannot be restored.");
                    PrepareReplacementMenu(replacementMenu, expectedMenu, selected);
                    if (Native.dvdnav_dup(out menuCopy, replacementMenu) != 1)
                        throw new IOException("Menu checkpoint cannot be restored.");
                }
            }
            catch (IOException e)
            {
                if (menuCopy != 0) Native.dvdnav_free_dup(menuCopy);
                if (replacementMenu != 0) Native.dvdnav_close(replacementMenu);
                if (replacement != 0) Native.dvdnav_close(replacement);
                Console.Error.WriteLine("DVD encoding: filter replacement rejected: " + e.Message);
                Reject("filter-checkpoint-unavailable"); return;
            }
            try { await CancelWorker(); }
            catch
            {
                if (menuCopy != 0) Native.dvdnav_free_dup(menuCopy);
                if (replacementMenu != 0) Native.dvdnav_close(replacementMenu);
                Native.dvdnav_close(replacement); throw;
            }
            var menuPoint = savedMenu;
            bool wasPaused = paused;
            CloseDisc();
            owner = handle = replacement; restoredMenuOwner = replacementMenu; menuCheckpoint = menuCopy; savedMenu = menuPoint;
            vts = domain = cell = 0; pending = null; subpicturePalette = null; opening = false;
            selectedFilter = id;
            long nextGeneration = generation + 1;
            Emit(new { signal = "filterResult", requestId = request, accepted = true, filterId = id, restart = true, nextGeneration });
            generation = nextGeneration;
            playback = Guid.Empty; paused = wasPaused; pauseAfterReady = wasPaused;
            Begin(preservePaused: true);
        }
    }

    private static void PrepareReplacementMenu(nint reader, Point expected, int selected)
    {
        // Checkpoints restore VM registers, not PCI/button caches. Read the saved
        // NAV on this independent reader; never swap the running worker's handle.
        if (Native.dvdnav_set_readahead_flag(reader, 0) != 1)
            throw new IOException("Menu checkpoint selection cannot be restored.");
        var watch = System.Diagnostics.Stopwatch.StartNew();
        byte[] block = new byte[2048];
        int menuVts = 0, menuDomain = 0, menuCell = 0;
        for (int count = 0; count < 1024 && watch.Elapsed < TimeSpan.FromSeconds(2); count++)
        {
            if (Native.dvdnav_get_next_block(reader, block, out int ev, out int length) != 1)
                break;
            if (ev == DvdNavigationEvent.DomainChanged) { menuVts = BitConverter.ToInt32(block, 8); menuDomain = BitConverter.ToInt32(block, 12); }
            if (ev == DvdNavigationEvent.CellChanged) menuCell = BitConverter.ToInt32(block, 0);
            if (ev is DvdNavigationEvent.Still or DvdNavigationEvent.Stop or DvdNavigationEvent.Wait) break;
            if (ev != DvdNavigationEvent.NavPacket) continue;
            nint pci = Native.dvdnav_get_current_nav_pci(reader);
            uint sector = unchecked((uint)Marshal.ReadInt32(pci));
            var navigation = NavReader.ParseSector(block.AsSpan(0, length), sector);
            if (menuVts != expected.Vts || menuDomain != expected.Domain || menuCell != expected.Cell ||
                sector != expected.Sector || Native.dvdnav_current_title_program(reader, out _, out int pgc, out _) != 1 || pgc != expected.Pgc ||
                navigation is null || expected.Navigation is null ||
                NavReader.HighlightKey(navigation) != NavReader.HighlightKey(expected.Navigation) ||
                Native.dvdnav_button_select(reader, pci, selected) != 1)
                throw new IOException($"Menu checkpoint navigation mismatch: VTS/domain/cell/sector={menuVts}/{menuDomain}/{menuCell}/{sector}; expected={expected.Vts}/{expected.Domain}/{expected.Cell}/{expected.Sector}; selectedButton={selected}.");
            return;
        }
        throw new IOException("Menu checkpoint navigation cannot be restored.");
    }
}
