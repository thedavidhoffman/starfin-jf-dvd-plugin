// libdvdnav ABI values. Keep Point.Event as int so unknown events remain representable.
static class DvdNavigationEvent
{
    internal const int Block = 0;
    internal const int Nop = 1;
    internal const int Still = 2;
    internal const int SubpictureChanged = 3;
    internal const int AudioChanged = 4;
    internal const int DomainChanged = 5;
    internal const int CellChanged = 6;
    internal const int NavPacket = 7;
    internal const int Stop = 8;
    internal const int Highlight = 9;
    internal const int PaletteChanged = 10;
    internal const int Hop = 12;
    internal const int Wait = 13;
}
