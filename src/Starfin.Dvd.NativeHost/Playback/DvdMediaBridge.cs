using System.Buffers;
using System.Buffers.Binary;
using System.Threading.Channels;

/// <summary>Bounded packet transport for rendered frames and PCM; the pipeline owns processes and cancellation.</summary>
sealed class DvdMediaBridge
{
    private readonly Channel<Packet> packets = Channel.CreateBounded<Packet>(new BoundedChannelOptions(2)
        { SingleReader = true, SingleWriter = false, FullMode = BoundedChannelFullMode.Wait });
    private readonly int frameBytes;
    private readonly bool hasAudio;
    private readonly ArrayPool<byte> buffers;
    public Stream Video { get; }
    private sealed record Packet(byte Kind, byte[]? Buffer = null, int Length = 0);

    public DvdMediaBridge(int width, int height, bool hasAudio, ArrayPool<byte>? buffers = null)
    {
        frameBytes = checked(width * height * 4);
        this.hasAudio = hasAudio;
        this.buffers = buffers ?? ArrayPool<byte>.Shared;
        Video = new FrameStream(this);
    }

    public ValueTask CompleteVideoAsync(CancellationToken token) => packets.Writer.WriteAsync(new Packet(3), token);

    public async Task ReadAudioAsync(Stream source, CancellationToken token)
    {
        byte[] buffer = new byte[8192];
        int carry = 0;
        while (true)
        {
            int count = await source.ReadAsync(buffer.AsMemory(carry), token);
            if (count == 0) break;
            count += carry;
            int aligned = count - count % 4;
            if (aligned > 0) await Enqueue(2, buffer.AsMemory(0, aligned), token);
            carry = count - aligned;
            buffer.AsSpan(aligned, carry).CopyTo(buffer);
        }
        if (carry != 0) throw new IOException("DVD decoder returned a truncated PCM sample.");
        await packets.Writer.WriteAsync(new Packet(4), token);
    }

    private async ValueTask Enqueue(byte kind, ReadOnlyMemory<byte> data, CancellationToken token)
    {
        byte[] buffer = buffers.Rent(data.Length);
        bool queued = false;
        try
        {
            data.CopyTo(buffer);
            await packets.Writer.WriteAsync(new Packet(kind, buffer, data.Length), token);
            queued = true;
        }
        finally { if (!queued) buffers.Return(buffer); }
    }

    public async Task WriteAsync(Stream destination, CancellationToken token)
    {
        byte[] header = new byte[8];
        int remaining = hasAudio ? 2 : 1;
        try
        {
            while (remaining > 0)
            {
                var packet = await packets.Reader.ReadAsync(token);
                try
                {
                    header[0] = packet.Kind;
                    BinaryPrimitives.WriteInt32LittleEndian(header.AsSpan(4), packet.Length);
                    await destination.WriteAsync(header, token);
                    if (packet.Buffer is not null) await destination.WriteAsync(packet.Buffer.AsMemory(0, packet.Length), token);
                    else remaining--;
                }
                finally { if (packet.Buffer is not null) buffers.Return(packet.Buffer); }
            }
            destination.Close();
        }
        finally
        {
            // Completing first rejects pending writers before draining their accepted buffers.
            packets.Writer.TryComplete();
            while (packets.Reader.TryRead(out var packet))
                if (packet.Buffer is not null) buffers.Return(packet.Buffer);
        }
    }

    private sealed class FrameStream(DvdMediaBridge owner) : Stream
    {
        public override ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default)
        {
            if (buffer.Length != owner.frameBytes) throw new IOException("DVD renderer returned a truncated frame.");
            return owner.Enqueue(1, buffer, cancellationToken);
        }
        public override bool CanRead => false;
        public override bool CanSeek => false;
        public override bool CanWrite => true;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        public override void Flush() { }
        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }
}
