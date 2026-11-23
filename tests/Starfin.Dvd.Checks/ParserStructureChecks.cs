using System.Buffers.Binary;
using Starfin.Dvd;

// Binary fixtures stay local to each format; mutations model authored corruption without real ISOs.
sealed class ParserStructureChecks(Action<bool, string> Check)
{
    public void Run()
    {
        DvdTimesAndBoundsAreValidated();
        AuthoredCellAnomaliesPreserveStructure();
        NavigationPacketsRespectPacketBoundaries();
    }

    void Reject(Action action, string name)
    {
        try { action(); } catch (InvalidDataException) { Check(true, name); return; }
        throw new Exception($"FAIL: {name} did not reject invalid data");
    }

    private void DvdTimesAndBoundsAreValidated()
    {
        Check(Math.Abs(IfoReader.DvdTime([0x01, 0x02, 0x03, 0x50]) - 3723.4) < .000001, "PAL BCD time and frame fraction");
        Check(Math.Abs(IfoReader.DvdTime([0, 0, 0, 0xc1]) - .033367) < .000001, "NTSC frame fraction");
        Reject(() => IfoReader.DvdTime([0, 0x6a, 0, 0]), "Malformed BCD rejected");
        Reject(() => new IfoReader(new byte[16]).U32(14), "Truncated table rejected");
        Reject(() => new IfoReader(new byte[16]).Expect("DVDVIDEO-VMG"), "Wrong IFO signature rejected");
    }

    private void AuthoredCellAnomaliesPreserveStructure()
    {
        var bytes = new byte[512];
        void U16(int p, int n) => BinaryPrimitives.WriteUInt16BigEndian(bytes.AsSpan(p, 2), (ushort)n);
        void U32(int p, uint n) => BinaryPrimitives.WriteUInt32BigEndian(bytes.AsSpan(p, 4), n);
        bytes[2] = 2; bytes[3] = 2; bytes[6] = 3;
        U16(230, 236); U16(232, 240); U16(234, 288);
        bytes[236] = 1; bytes[237] = 2;
        bytes[246] = 1; bytes[270] = 2;
        U32(248, 0); U32(260, 9); U32(272, 10); U32(284, 19);
        U16(288, 1); bytes[291] = 1; U16(292, 1); bytes[295] = 2;
        var pgc = new IfoReader(bytes).ProgramChain(0, 1);
        Check(pgc.ProgramStartCells.SequenceEqual([1, 2]) && pgc.Cells[1].FirstSector == 10 && pgc.Cells[1].Seconds == 2, "PGC program-to-cell mapping");
        bytes[237] = 3;
        Reject(() => new IfoReader(bytes).ProgramChain(0, 1), "Out-of-range program cell rejected");
        bytes[237] = 0;
        var mappingWarnings = new List<string>();
        var malformedPgc = new IfoReader(bytes, IfoReadPolicy.PreserveAuthoredAnomalies, mappingWarnings.Add).ProgramChain(0, 1);
        Check(malformedPgc.ProgramStartCells.SequenceEqual([1, 0]) && mappingWarnings.Count == 1,
            "Malformed program preserved with warning instead of guessed cell");
        var chapterBytes = new byte[4096];
        BinaryPrimitives.WriteUInt32BigEndian(chapterBytes.AsSpan(0xc8, 4), 1);
        BinaryPrimitives.WriteUInt16BigEndian(chapterBytes.AsSpan(2048, 2), 1);
        BinaryPrimitives.WriteUInt32BigEndian(chapterBytes.AsSpan(2052, 4), 19);
        BinaryPrimitives.WriteUInt32BigEndian(chapterBytes.AsSpan(2056, 4), 12);
        BinaryPrimitives.WriteUInt16BigEndian(chapterBytes.AsSpan(2060, 2), 1);
        BinaryPrimitives.WriteUInt16BigEndian(chapterBytes.AsSpan(2062, 2), 1);
        BinaryPrimitives.WriteUInt16BigEndian(chapterBytes.AsSpan(2064, 2), 1);
        BinaryPrimitives.WriteUInt16BigEndian(chapterBytes.AsSpan(2066, 2), 2);
        var preservedChapters = new IfoReader(chapterBytes, IfoReadPolicy.PreserveAuthoredAnomalies, mappingWarnings.Add).Chapters(1, [malformedPgc]);
        Check(preservedChapters.Count == 2 && preservedChapters[0].StartSecondsInPgc == 0
            && preservedChapters[1] is { Number: 2, Program: 2, StartCell: 0, StartSecondsInPgc: null }
            && mappingWarnings.Count == 2, "Invalid chapter retains numbering without fabricated timing");
        Reject(() => new IfoReader(chapterBytes).Chapters(1, [malformedPgc]), "Strict chapter parsing rejects invalid cell");
        bytes[237] = 2; U32(248, 32862); U32(260, 27846);
        Reject(() => new IfoReader(bytes).ProgramChain(0, 1), "Strict parsing rejects reversed cell sectors");
        var rangeWarnings = new List<string>();
        var reversedPgc = new IfoReader(bytes, IfoReadPolicy.PreserveAuthoredAnomalies, rangeWarnings.Add).ProgramChain(0, 1);
        Check(reversedPgc.Cells.Count == 2 && reversedPgc.ProgramStartCells.SequenceEqual([1, 2])
            && reversedPgc.Cells[0] is { Number: 1, FirstSector: 32862, LastSector: 27846 }
            && reversedPgc.Cells[1] is { Number: 2, FirstSector: 10, LastSector: 19 }
            && rangeWarnings.Single().Contains("PGC 1 at IFO offset 0, cell 1"),
            "Tolerant parsing preserves reversed sectors and cell/program numbering with context");
        var reversedChapters = new IfoReader(chapterBytes, IfoReadPolicy.PreserveAuthoredAnomalies, rangeWarnings.Add).Chapters(1, [reversedPgc]);
        Check(reversedChapters.Select(c => c.StartCell).SequenceEqual([1, 2])
            && reversedChapters.All(c => c.StartSecondsInPgc is null),
            "Reversed PGC has no inferred chapter times, including chapters after invalid cell");
        var rangeAssets = new Dictionary<string, MenuAsset>();
        DiscInspector.AddMenuAssets(rangeAssets, 1, [new("en", 0, [reversedPgc])], rangeWarnings);
        Check(rangeAssets.Count == 1 && rangeAssets.Values.Single() is { FirstSector: 10, LastSector: 19 }
            && rangeAssets.Values.Single().UsedBy.SequenceEqual(["en/pgc1/cell2"])
            && reversedPgc.Cells.Count == 2 && rangeWarnings.Last().Contains("menu asset skipped"),
            "Reversed menu cell excluded from extraction while valid cell and authored structure survive");
        U32(248, 0); U32(260, 9);
        var validChapters = new IfoReader(chapterBytes).Chapters(1, [new IfoReader(bytes).ProgramChain(0, 1)]);
        Check(validChapters.Select(c => c.StartSecondsInPgc).SequenceEqual(new double?[] { 0, 1 }),
            "Valid sequential chapter timing remains unchanged");
    }

    private void NavigationPacketsRespectPacketBoundaries()
    {
        var sector = new byte[2048];
        sector[2] = 1; sector[3] = 0xbf; sector[4] = 3; sector[5] = 0xd4;
        int pci = 7;
        sector[pci + 97] = 1; sector[pci + 110] = 0x10; sector[pci + 113] = 1;
        int button = pci + 142;
        void Packed(int p, int n) { sector[p] = (byte)(n >> 16); sector[p + 1] = (byte)(n >> 8); sector[p + 2] = (byte)n; }
        Packed(button, (1 << 22) | (100 << 12) | 199); Packed(button + 3, (50 << 12) | 99);
        sector[button + 6] = 1; sector[button + 10] = 0x30; sector[button + 11] = 3; sector[button + 15] = 5;
        var nav = NavReader.ParseSector(sector, 12)!;
        Check(nav.Buttons[0] is { X: 100, Y: 50, Width: 100, Height: 50, ColorIndex: 1, Up: 1, CommandHex: "3003000000050000" }, "PCI button rectangle, neighbors, and command");
        Check(NavReader.ParseSector(new byte[2048], 0) is null, "Non-NAV sector ignored");
        sector[pci + 113] = 37;
        Reject(() => NavReader.ParseSector(sector, 0), "Invalid button count rejected");
        // Raiders VTS02 menu sector 112862: apparent private_stream_2 signature lies
        // inside the video PES payload at offset 21, not at a packet boundary.
        var videoSector = new byte[2048];
        Convert.FromHexString("000001BA4400A6CAC6510189C3F8000001E007EC81000001BFB71D002BEF49CF").CopyTo(videoSector, 0);
        Check(NavReader.ParseSector(videoSector, 112862) is null, "Video payload PCI lookalike ignored at actual Raiders packet boundaries");
        var truncated = new byte[2048];
        truncated[2] = 1; truncated[3] = 0xbf; truncated[4] = 0xff; truncated[5] = 0xff;
        Reject(() => NavReader.ParseSector(truncated, 7), "Genuine truncated packet rejected");
        sector[pci + 113] = 1;
        var packedSector = new byte[2048];
        packedSector[2] = 1; packedSector[3] = 0xba;
        sector.AsSpan(0, 986).CopyTo(packedSector.AsSpan(14));
        Check(NavReader.ParseSector(packedSector, 8)?.Buttons[0].X == 100, "PCI after pack header decoded");
    }
}
