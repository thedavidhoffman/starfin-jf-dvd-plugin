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
}
