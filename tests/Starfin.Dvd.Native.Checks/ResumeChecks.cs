sealed partial class DvdEngine
{
    private DvdEngine(bool fixture)
    {
        iso = ffmpeg = root = "";
        logger = (_, _, _, _) => { };
        checkpointEnabled = fixture;
    }
    internal static void CheckResumeTimeline()
    {
        using var engine = new DvdEngine(true);
        engine.playback = Guid.NewGuid();
        Point PointAt(double seconds) => new(7, [], 0, 1, 2, 1, Title: 5,
            NavStart: (uint)(90000 * (seconds + 100)), Checkpoint: new byte[480], PgcTime: seconds + 300);
        engine.BeginCheckpointTimeline(PointAt(0));
        for (int i = 0; i <= 30; i++) engine.IndexCheckpoint(PointAt(i));
        NativeChecks.Expect(engine.SelectBookmark(engine.playback, 5) == null, "Unconfirmed presentation time never saves a bookmark");
        engine.originConfirmed = true;
        NativeChecks.Expect(engine.SelectBookmark(engine.playback, 5)?.PgcPositionSeconds == 304, "Report maps behind viewer, not reader at 330 seconds");
        NativeChecks.Expect(engine.SelectBookmark(engine.playback, 0)?.PgcPositionSeconds == 300, "Initial bookmark preserves chapter-entry title position");
        NativeChecks.Expect(engine.SelectBookmark(Guid.NewGuid(), 5) == null, "Stale playback cannot capture replacement state");
        NativeChecks.Expect(engine.SelectBookmark(engine.playback, 50) == null, "Future positions do not use latest reader state");
        engine.IndexCheckpoint(PointAt(0));
        NativeChecks.Expect(engine.SelectBookmark(engine.playback, 5) == null, "Timestamp reset disables ambiguous mapping");
        engine.BeginCheckpointTimeline(PointAt(0)); engine.originConfirmed = true;
        for (int i = 0; i <= 400; i++) engine.IndexCheckpoint(PointAt(i));
        NativeChecks.Expect(engine.checkpoints.Count <= 301 && engine.SelectBookmark(engine.playback, 5) == null, "Bounded history rejects evicted positions");
        engine.IndexCheckpoint(PointAt(405));
        NativeChecks.Expect(!engine.mappingValid, "Unexpected timestamp jump cannot silently move resume ahead");
        CheckResumePackets();
    }

    private static void CheckResumePackets()
    {
        using var engine = new DvdEngine(true);
        engine.playback = Guid.NewGuid();
        Point start = new(7, [], 0, 1, 2, 1, Title: 5, NavStart: 9000000,
            Checkpoint: new byte[480], PgcTime: 300);
        void Reset() { engine.BeginCheckpointTimeline(start); engine.IndexCheckpoint(start); }
        void Observe(byte[] data) => engine.ObserveInputTimestamps(new(0, data, data.Length, 1, 2, 1));
        static byte[] Pes(byte stream, long pts, byte[] payload)
        {
            int length = 8 + payload.Length;
            byte[] packet = new byte[6 + length];
            packet[2] = 1; packet[3] = stream; packet[4] = (byte)(length >> 8); packet[5] = (byte)length;
            packet[6] = 0x80; packet[7] = 0x80; packet[8] = 5;
            packet[9] = (byte)(0x21 | ((pts >> 29) & 14)); packet[10] = (byte)(pts >> 22);
            packet[11] = (byte)(((pts >> 14) & 254) | 1); packet[12] = (byte)(pts >> 7);
            packet[13] = (byte)(((pts << 1) & 254) | 1);
            payload.CopyTo(packet, 14); return packet;
        }
        static byte[] Pack(params byte[][] packets)
        {
            // Exercise pack stuffing as well as multiple packets in one sector.
            byte[] header = [0, 0, 1, 0xba, 0x44, 0, 4, 0, 4, 1, 0, 0, 3, 0xfb, 0xff, 0xff, 0xff];
            return header.Concat(packets.SelectMany(p => p)).ToArray();
        }
        // Exact false-header pattern encountered inside compressed video; its
        // apparent packet length is nonsense and it must never be inspected.
        byte[] fake = Convert.FromHexString("000001d07696bada71274769674769672876967c76967017476967c76967");
        Reset();
        Observe(Pack(Pes(0xe0, 9006006, fake), Pes(0xbd, 8991000, [0x80, 1, 0, 0])));
        NativeChecks.Expect(engine.mappingValid && engine.originConfirmed && engine.initialStreams.SetEquals([0xe0, 0x180]),
            "Payload lookalike is skipped while real video and audio timestamps are recognized");
        NativeChecks.Expect(engine.SelectBookmark(engine.playback, 0)?.PgcPositionSeconds == 300,
            "Embedded false header does not freeze resume saves");
        Observe(Pack(Pes(0xe0, 9010000, fake)));
        NativeChecks.Expect(engine.mappingValid, "Later payload lookalikes cannot introduce phantom streams");

        Reset();
        byte[] padding = [0, 0, 1, 0xbe, 0, (byte)fake.Length, .. fake];
        Observe(Pack(padding, Pes(0xe0, 9000000, [])));
        NativeChecks.Expect(engine.mappingValid && engine.initialStreams.SetEquals([0xe0]), "Padding payload is skipped by its declared length");
        Reset();
        Observe(Pack([0, 0, 1, 0xe0, 0, 3, 0x80, 0, 0], Pes(0xe0, 9000000, [])));
        NativeChecks.Expect(engine.mappingValid && engine.originConfirmed, "Timestamp-free packet does not hide the next real PES timestamp");
        Reset();
        var ptsAndDts = Pes(0xe0, 9000000, new byte[5]);
        ptsAndDts[7] = 0xc0; ptsAndDts[8] = 10; ptsAndDts[9] |= 0x10;
        ptsAndDts[14] = 0x11; ptsAndDts[16] = ptsAndDts[18] = 1;
        Observe(Pack(ptsAndDts));
        NativeChecks.Expect(engine.mappingValid && engine.originConfirmed, "PTS plus DTS header is accepted");
        Reset();
        Observe(Pack(Pes(0xe0, 9000000, []), Pes(0xbd, 8991000, [0x20, .. fake])));
        NativeChecks.Expect(engine.mappingValid && engine.initialStreams.SetEquals([0xe0]), "Subtitle packets are not treated as audio");
        Reset();
        Observe(Pack(Pes(0xe0, 9000000, []), Pes(0xbd, 8100000, [0x80])));
        NativeChecks.Expect(!engine.mappingValid && engine.checkpointReason.StartsWith("initial-timestamp-offset:"),
            "Genuine audio timestamp offset still disables unsafe bookmarks");

        var truncated = Pack(Pes(0xe0, 9000000, []))[..^1];
        var oversizedHeader = Pes(0xe0, 9000000, []); oversizedHeader[8] = 200;
        var badMarker = Pes(0xe0, 9000000, []); badMarker[13] &= 0xfe;
        foreach (var invalid in new[] { Array.Empty<byte>(), new byte[14], truncated,
            Pack([0, 0, 1, 0xe0, 0, 0]), Pack(oversizedHeader), Pack(badMarker),
            Pack(Pes(0xe0, 9000000, []), [0, 0, 1]) })
        {
            Reset(); Observe(invalid);
            NativeChecks.Expect(!engine.mappingValid && engine.SelectBookmark(engine.playback, 0) == null,
                "Malformed or truncated packet fails closed without payload resynchronization");
        }
    }
}
