using System.Buffers;
using System.Buffers.Binary;
using System.Collections.Concurrent;
using System.Threading.Channels;

static class MediaBridgeTransportChecks
{
    internal static async Task Run()
    {
        await FullQueue("drain");
        await FullQueue("cancel");
        await FullQueue("destination-failure");
        await FragmentedAudio(false);
        await FragmentedAudio(true);
        Console.WriteLine("PASS managed media bridge: backpressure, cancellation, failed destination, fragmented PCM and buffer ownership");
    }

    private static async Task FullQueue(string outcome)
    {
        var pool = new TrackingPool();
        var bridge = new DvdMediaBridge(1, 1, false, pool);
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        using var destination = new BlockedDestination();
        var writer = bridge.WriteAsync(destination, deadline.Token);
        Task pending = Task.CompletedTask;
        try
        {
            await bridge.Video.WriteAsync(new byte[4], deadline.Token);
            await destination.Entered.Task.WaitAsync(deadline.Token);
            await bridge.Video.WriteAsync(new byte[4], deadline.Token);
            await bridge.Video.WriteAsync(new byte[4], deadline.Token);
            pending = bridge.Video.WriteAsync(new byte[4], deadline.Token).AsTask();
            NativeChecks.Expect(!pending.IsCompleted && pool.Outstanding == 4,
                outcome + ": blocked destination holds one packet, queues two, and backpressures the next producer");
            if (outcome == "drain")
            {
                destination.Release.TrySetResult();
                await pending.WaitAsync(deadline.Token);
                await bridge.CompleteVideoAsync(deadline.Token);
                await writer.WaitAsync(deadline.Token);
                NativeChecks.Expect(destination.Length == 4 * (8 + 4) + 8, "Resuming destination drains every frame and exactly one EOF");
            }
            else
            {
                if (outcome == "cancel") deadline.Cancel();
                else destination.Release.TrySetException(new IOException("Injected destination failure"));
                Exception writeFailure = await Failure(writer);
                Exception producerFailure = await Failure(pending);
                NativeChecks.Expect(outcome == "cancel" ? writeFailure is OperationCanceledException : writeFailure is IOException,
                    outcome + ": writer reports the original failure");
                NativeChecks.Expect(producerFailure is OperationCanceledException or ChannelClosedException,
                    outcome + ": blocked producer is released without accepting another packet");
                NativeChecks.Expect(!destination.Closed, outcome + ": failed writer does not signal successful completion");
            }
        }
        finally
        {
            deadline.Cancel();
            await Observe(writer, pending);
        }
        NativeChecks.Expect(pool.Outstanding == 0, outcome + ": all rented buffers returned exactly once");
    }

    private static async Task FragmentedAudio(bool truncated)
    {
        var pool = new TrackingPool();
        var bridge = new DvdMediaBridge(1, 1, true, pool);
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        using var destination = new MemoryStream();
        byte[] pcm = Enumerable.Range(0, truncated ? 11 : 12).Select(i => (byte)i).ToArray();
        using var source = new FragmentedSource(pcm);
        var writer = bridge.WriteAsync(destination, deadline.Token);
        Task producer = bridge.ReadAudioAsync(source, deadline.Token);
        try
        {
            await bridge.Video.WriteAsync(new byte[4], deadline.Token);
            await bridge.CompleteVideoAsync(deadline.Token);
            if (truncated)
            {
                NativeChecks.Expect(await Failure(producer) is IOException, "Partial final PCM sample rejects the producer");
                NativeChecks.Expect(!writer.IsCompleted, "Missing audio EOF cannot complete the bridge successfully");
                deadline.Cancel();
                NativeChecks.Expect(await Failure(writer) is OperationCanceledException, "Pipeline cancellation releases writer after producer failure");
            }
            else
            {
                await producer.WaitAsync(deadline.Token);
                await writer.WaitAsync(deadline.Token);
                byte[] packets = destination.ToArray();
                var recovered = new List<byte>(); int audioEnds = 0, videoEnds = 0;
                for (int offset = 0; offset < packets.Length;)
                {
                    byte kind = packets[offset];
                    int count = BinaryPrimitives.ReadInt32LittleEndian(packets.AsSpan(offset + 4));
                    if (kind == 2)
                    {
                        NativeChecks.Expect(count % 4 == 0, "Fragmented reads produce only complete stereo samples");
                        recovered.AddRange(packets.AsSpan(offset + 8, count).ToArray());
                    }
                    if (kind == 3) videoEnds++;
                    if (kind == 4) audioEnds++;
                    offset += 8 + count;
                }
                NativeChecks.Expect(recovered.SequenceEqual(pcm) && audioEnds == 1 && videoEnds == 1,
                    "Fragmented PCM preserves all bytes and emits exactly one EOF for each track");
            }
        }
        finally { deadline.Cancel(); await Observe(writer, producer); }
        NativeChecks.Expect(pool.Outstanding == 0, "Fragmented PCM returns every rented buffer");
    }

    private static async Task<Exception> Failure(Task task)
    {
        try { await task.WaitAsync(TimeSpan.FromSeconds(5)); }
        catch (Exception error) when (error is not TimeoutException) { return error; }
        throw new Exception("Expected task failure");
    }

    private static async Task Observe(params Task[] tasks)
    {
        try { await Task.WhenAll(tasks).WaitAsync(TimeSpan.FromSeconds(5)); }
        catch (Exception error) when (error is not TimeoutException) { }
    }

    private sealed class TrackingPool : ArrayPool<byte>
    {
        private readonly ConcurrentDictionary<byte[], byte> rented = new();
        internal int Outstanding => rented.Count;
        public override byte[] Rent(int minimumLength)
        {
            var buffer = new byte[minimumLength]; rented.TryAdd(buffer, 0); return buffer;
        }
        public override void Return(byte[] array, bool clearArray = false)
        {
            if (!rented.TryRemove(array, out _)) throw new InvalidOperationException("Buffer returned twice or to the wrong pool");
        }
    }

    private sealed class BlockedDestination : MemoryStream
    {
        internal TaskCompletionSource Entered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal TaskCompletionSource Release { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal bool Closed { get; private set; }
        public override async ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default)
        {
            Entered.TrySetResult();
            await Release.Task.WaitAsync(cancellationToken);
            await base.WriteAsync(buffer, cancellationToken);
        }
        // Preserve the bytes for assertions while recording successful transport completion.
        public override void Close() { Closed = true; }
    }

    private sealed class FragmentedSource(byte[] bytes) : MemoryStream(bytes)
    {
        private int reads;
        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
            => base.ReadAsync(buffer[..Math.Min(buffer.Length, 1 + reads++ % 3)], cancellationToken);
    }
}
