using System.Diagnostics;
using System.Text.Json;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc.Filters;
using Starfin.Dvd.Plugin.Import;

namespace Starfin.Dvd.Plugin.Playback;

/// <summary>Observes MVC response lifetime without changing request handling.</summary>
public sealed class DvdRequestDiagnostics(OperationLog log) : IAsyncResourceFilter
{
    public async Task OnResourceExecutionAsync(ResourceExecutingContext context, ResourceExecutionDelegate next)
    {
        if (!log.PlaybackDiagnosticsEnabled) { await next(); return; }
        var http = context.HttpContext;
        var route = context.RouteData.Values;
        // Only allowlisted metadata is logged, never URLs or credentials.
        var client = await DvdClientIdentity.ReadAsync(http);
        var userId = DvdBookmarkStore.UserId(http.User);
        Guid? Id(string key) => Guid.TryParse(route[key]?.ToString(), out var id) ? id : null;
        var discId = Id("discId");
        var sessionId = Id("sessionId");
        var playbackId = Id("playbackId");
        var controller = route["controller"]?.ToString();
        var action = route["action"]?.ToString();
        var observer = new DvdRequestObservation(http, (outcome, elapsedMs) => log.Write("INFO",
            "DVD playback diagnostic: " + JsonSerializer.Serialize(new
            {
                eventName = "http-request", serverRequestId = http.TraceIdentifier,
                controller, action, discId, sessionId, playbackId,
                userId, deviceId = client.DeviceId, deviceName = client.DeviceName, client = client.Client, clientVersion = client.Version,
                status = http.Response.StatusCode, outcome, elapsedMs
            }), disc: discId));
        http.Response.RegisterForDispose(observer);
        observer.Start();
        try
        {
            var result = await next();
            if (result.Exception is not null && !result.ExceptionHandled) observer.Finish("execution-failed");
        }
        catch
        {
            observer.Finish(http.RequestAborted.IsCancellationRequested ? "request-aborted" : "execution-failed");
            throw;
        }
    }
}

/// <summary>Owns one request's terminal event and cancellation registration.</summary>
internal sealed class DvdRequestObservation(HttpContext http, Action<string, double> write) : IDisposable
{
    private readonly Stopwatch clock = Stopwatch.StartNew();
    private CancellationTokenRegistration cancellation;
    private int finished;

    public void Start()
    {
        Log("received");
        http.Response.OnCompleted(() => { Finish("response-completed"); return Task.CompletedTask; });
        cancellation = http.RequestAborted.Register(() => Finish("request-aborted"));
        if (Volatile.Read(ref finished) != 0) cancellation.Unregister();
    }

    public void Finish(string outcome)
    {
        if (Interlocked.Exchange(ref finished, 1) != 0) return;
        cancellation.Unregister();
        Log(outcome);
    }

    private void Log(string outcome)
    {
        try { write(outcome, clock.Elapsed.TotalMilliseconds); }
        catch { /* Diagnostics must never fail a request or cancellation callback. */ }
    }

    public void Dispose() => cancellation.Dispose();
}
