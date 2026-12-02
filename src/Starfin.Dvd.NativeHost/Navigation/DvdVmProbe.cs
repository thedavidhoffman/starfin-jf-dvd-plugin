sealed partial class DvdEngine
{
    private VmProbe? activeProbe;

    private VmProbe? BeginProbe()
        => Native.dvdnav_dup(out nint duplicate, handle) == 1 ? new VmProbe(this, duplicate) : null;

    /// <summary>Worker-only transaction. A nested probe always returns to its parent reader.</summary>
    private sealed class VmProbe : IDisposable
    {
        private readonly DvdEngine engine;
        private readonly VmProbe? parent;
        private readonly nint original, duplicate;
        private readonly (int Vts, int Domain, int Cell) coordinates;
        private readonly string? palette;
        private bool committed, detached, disposed;

        internal VmProbe(DvdEngine engine, nint duplicate)
        {
            this.engine = engine; this.duplicate = duplicate;
            original = engine.handle; parent = engine.activeProbe;
            coordinates = (engine.vts, engine.domain, engine.cell); palette = engine.subpicturePalette;
            engine.activeProbe = this; engine.handle = duplicate;
            engine.eventCount = 0; engine.eventWatch.Restart();
        }

        internal void Commit()
        {
            EnsureCurrent();
            if (parent is not null) throw new InvalidOperationException("A nested probe cannot replace its parent's reader.");
            committed = true;
        }

        internal nint Detach()
        {
            EnsureCurrent();
            // Timed menus retain the snapshot, but park the active VM at the shown
            // menu. The timer owns the detached snapshot until cancellation/expiry.
            detached = true;
            return duplicate;
        }

        private void EnsureCurrent()
        {
            if (disposed || committed || detached || engine.activeProbe != this)
                throw new InvalidOperationException("Native probe ownership is no longer available.");
        }

        public void Dispose()
        {
            if (disposed) return;
            if (engine.activeProbe != this) throw new InvalidOperationException("Dispose nested probes before their parent.");
            disposed = true; engine.activeProbe = parent;
            if (committed)
            {
                // Duplicates share the root owner's disc reader; it must outlive them.
                if (original != engine.owner) Native.dvdnav_free_dup(original);
            }
            else
            {
                engine.handle = original;
                (engine.vts, engine.domain, engine.cell) = coordinates;
                engine.subpicturePalette = palette;
                if (!detached) Native.dvdnav_free_dup(duplicate);
            }
            engine.eventCount = 0; engine.eventWatch.Restart();
        }
    }

    private static void PrepareMenuReader(nint reader, Point expected, int selected, bool allowUnidentifiedVideoManagerMenu = false)
    {
        // Restored checkpoints need PCI/button caches; duplicated readers reopen
        // their VOB and replay initialization, including forced default selection.
        // Reapply the saved selection only after the exact starting NAV is ready,
        // so later authored selection changes remain effective.
        if (Native.dvdnav_set_readahead_flag(reader, 0) != 1)
            throw new IOException("Menu checkpoint selection cannot be restored.");
        var watch = System.Diagnostics.Stopwatch.StartNew();
        byte[] block = new byte[2048];
        int menuVts = 0, menuDomain = 0, menuCell = 0;
        uint? previousSector = null;
        for (int count = 0; count < 1024 && watch.Elapsed < TimeSpan.FromSeconds(2); count++)
        {
            if (Native.dvdnav_get_next_block(reader, block, out int ev, out int length) != 1)
                break;
            if (ev == DvdNavigationEvent.DomainChanged) { menuVts = BitConverter.ToInt32(block, 8); menuDomain = BitConverter.ToInt32(block, 12); }
            if (ev == DvdNavigationEvent.CellChanged) menuCell = BitConverter.ToInt32(block, 0);
            if (ev is DvdNavigationEvent.Still or DvdNavigationEvent.Stop or DvdNavigationEvent.Wait) break;
            if (ev != DvdNavigationEvent.NavPacket) continue;
            nint pci = Native.dvdnav_get_current_nav_pci(reader);
            uint sector = unchecked((uint)System.Runtime.InteropServices.Marshal.ReadInt32(pci));
            // A checkpoint can reopen at the preceding VOBU (Willy Wonka's
            // interactive NAV is 2584, but its duplicate starts at 2480).
            // Walk forward only within the saved cell/PGC; never follow a loop
            // or cross a navigation boundary while restoring the selection.
            bool sameCell = menuVts == expected.Vts && menuDomain == expected.Domain && menuCell == expected.Cell;
            bool hasPgc = Native.dvdnav_current_title_program(reader, out _, out int pgc, out _) == 1;
            bool samePgc = hasPgc && expected.Pgc > 0 && pgc == expected.Pgc;
            if (sameCell && samePgc && sector < expected.Sector && (previousSector == null || sector > previousSector))
            {
                previousSector = sector;
                continue;
            }
            var navigation = Starfin.Dvd.NavReader.ParseSector(block.AsSpan(0, length), sector);
            // Before a VTS is open, the video-manager menu has no PGC identity
            // through this API. Accept only the exact NAV, never a forward search.
            bool exactUnidentifiedVmg = allowUnidentifiedVideoManagerMenu &&
                !hasPgc && expected.Pgc == 0 && expected.Domain == 4 && expected.Vts == -1;
            if (!sameCell || sector != expected.Sector || !(samePgc || exactUnidentifiedVmg) ||
                navigation is null || expected.Navigation is null ||
                Starfin.Dvd.NavReader.HighlightKey(navigation) != Starfin.Dvd.NavReader.HighlightKey(expected.Navigation) ||
                Native.dvdnav_button_select(reader, pci, selected) != 1)
                throw new IOException($"Menu checkpoint navigation mismatch: VTS/domain/cell/sector={menuVts}/{menuDomain}/{menuCell}/{sector}; expected={expected.Vts}/{expected.Domain}/{expected.Cell}/{expected.Sector}; selectedButton={selected}.");
            return;
        }
        throw new IOException("Menu checkpoint navigation cannot be restored.");
    }
}
