using System.Globalization;
using System.Net;
using System.Net.Sockets;

/// <summary>Bounded source, pre-encode and mux telemetry channels, separate from diagnostic stderr.</summary>
sealed class CheckpointTelemetry : IDisposable
{
    private readonly CancellationTokenSource lifetime = new();
    private readonly List<TcpListener> listeners = [];
    private readonly List<Task> readers = [];
    private readonly Action<string> reject;
    internal string Source { get; }
    internal string Encoding { get; }
    internal string Output { get; }
    internal CheckpointTelemetry(Action<string> source, Action<string> encoding, Action<string> output, Action<string> reject)
    {
        this.reject = reject;
        Source = Listen(source); Encoding = Listen(encoding); Output = Listen(output);
    }
    private string Listen(Action<string> observe)
    {
        var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start(1); listeners.Add(listener);
        readers.Add(Read(listener, observe));
        return $"tcp://127.0.0.1:{((IPEndPoint)listener.LocalEndpoint).Port}";
    }
    private async Task Read(TcpListener listener, Action<string> observe)
    {
        try
        {
            using var connection = await listener.AcceptTcpClientAsync(lifetime.Token);
            listener.Stop();
            using var reader = new StreamReader(connection.GetStream());
            // FFmpeg emits short fixed-format records. Limit malformed input too.
            var buffer = new char[1024]; var line = new System.Text.StringBuilder();
            int count;
            while ((count = await reader.ReadAsync(buffer.AsMemory(), lifetime.Token)) > 0)
                for (int i = 0; i < count; i++)
                    if (buffer[i] == '\n') { observe(line.ToString()); line.Clear(); }
                    else if (line.Length < 512) line.Append(buffer[i]);
                    else throw new IOException("oversized-record");
            if (line.Length != 0) reject("incomplete-telemetry-record");
        }
        catch (Exception e) when (e is IOException or OperationCanceledException or SocketException or ObjectDisposedException)
        { if (!lifetime.IsCancellationRequested) reject("telemetry-transport-failed"); }
    }
    internal async Task CompleteAsync(CancellationToken token)
    {
        try { await Task.WhenAll(readers).WaitAsync(TimeSpan.FromSeconds(5), token); }
        catch (TimeoutException) { reject("telemetry-incomplete"); }
    }
    public void Dispose()
    {
        lifetime.Cancel(); foreach (var listener in listeners) listener.Stop();
        _ = Task.WhenAll(readers).ContinueWith(_ => lifetime.Dispose(), TaskScheduler.Default);
    }
}

