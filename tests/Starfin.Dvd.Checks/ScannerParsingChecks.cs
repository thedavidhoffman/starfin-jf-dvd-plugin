using System.Buffers.Binary;
using Starfin.Dvd;

static class ScannerParsingChecks
{
    internal static void Run(Action<bool, string> check)
    {
        byte[] data = new byte[1024];
        void W16(int at, int value) => BinaryPrimitives.WriteUInt16BigEndian(data.AsSpan(at), (ushort)value);
        void W32(int at, uint value) => BinaryPrimitives.WriteUInt32BigEndian(data.AsSpan(at), value);
        void Reject(Action action, string label)
        {
            try { action(); throw new Exception("Accepted malformed table: " + label); }
            catch (InvalidDataException) { check(true, label); }
        }
        W16(16, 1); W32(20, 7); W32(28, 112);
        Reject(() => new IfoReader(data).PgcTable(16), "PGC directory must fit declared table");
        W32(20, 255); W32(28, 300);
        Reject(() => new IfoReader(data).PgcTable(16), "PGC pointer cannot leave table even inside file");
        W32(28, 16);
        check(new IfoReader(data).PgcTable(16).Count == 1, "PGC exactly inside owning table is accepted");
        data[34] = 1; W16(262, 240);
        Reject(() => new IfoReader(data).PgcTable(16), "PGC payload cannot escape owning table");
        data[34] = 0;
        W16(400, 1); W32(404, 31); W32(412, 16);
        W16(416, 0); W32(420, 100);
        Reject(() => new IfoReader(data).Menus(400), "Nested language table cannot exceed outer table");
        W32(420, 15);
        check(new IfoReader(data).Menus(400).Count == 1, "Valid nested menu table accepted");
        data = new byte[4096]; W32(0xc8, 1); W16(2048, 1); W32(2052, 15); W32(2056, 100);
        Reject(() => new IfoReader(data).Chapters(1, []), "PTT offset cannot leave chapter table");
        W32(2056, 16);
        check(new IfoReader(data).Chapters(1, []).Count == 0, "Empty authored chapter range at table end is retained");
        Array.Clear(data); data[2] = 1; W16(230, 236); data[236] = 0;
        int warnings = 0;
        Reject(() => new IfoReader(data, warning: _ => warnings++).ProgramChain(0, 1), "Logger does not enable tolerant parsing");
        check(new IfoReader(data, IfoReadPolicy.PreserveAuthoredAnomalies).ProgramChain(0, 1).ProgramStartCells[0] == 0,
            "Explicit tolerant parsing works without a logger");
        check(warnings == 0, "Strict parsing does not emit a tolerated-anomaly warning");
    }
}
