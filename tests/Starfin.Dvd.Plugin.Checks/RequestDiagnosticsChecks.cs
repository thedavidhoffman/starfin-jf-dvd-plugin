using Microsoft.AspNetCore.Http;
using Starfin.Dvd.Plugin.Playback;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Abstractions;
using Microsoft.AspNetCore.Mvc.Filters;
using Microsoft.AspNetCore.Mvc.ModelBinding;
using Microsoft.AspNetCore.Routing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.Logging.Abstractions;
using Starfin.Dvd.Plugin.Import;

static class RequestDiagnosticsChecks
{
    public static async Task ResponseLifetime()
    {
        var completed = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        var builder = WebApplication.CreateBuilder();
        builder.WebHost.UseTestServer();
        await using var app = builder.Build();
        app.Run(async http =>
        {
            var observation = new DvdRequestObservation(http, (state, _) =>
            {
                if (state != "received") completed.TrySetResult(state);
            });
            http.Response.RegisterForDispose(observation);
            observation.Start();
            await http.Response.WriteAsync("unchanged");
        });
        await app.StartAsync();
        using var client = app.GetTestClient();
        if (await client.GetStringAsync("/") != "unchanged" ||
            await completed.Task.WaitAsync(TimeSpan.FromSeconds(5)) != "response-completed")
            throw new Exception("Response completion hook failed");

        var root = Path.Combine(Path.GetTempPath(), "dvd-disabled-diagnostics-" + Guid.NewGuid().ToString("N"));
        var log = new OperationLog(new ImportPaths(root, root), NullLogger<OperationLog>.Instance, () => false);
        var filter = new DvdRequestDiagnostics(log);
        var action = new ActionContext(new DefaultHttpContext(), new RouteData(), new ActionDescriptor());
        var filters = new List<IFilterMetadata>();
        var context = new ResourceExecutingContext(action, filters, new List<IValueProviderFactory>());
        bool invoked = false;
        await filter.OnResourceExecutionAsync(context, () =>
        {
            invoked = true;
            return Task.FromResult(new ResourceExecutedContext(action, filters));
        });
        if (!invoked || Directory.Exists(root)) throw new Exception("Disabled diagnostics did not bypass observation");
        Console.WriteLine("PASS real response completion hook and disabled diagnostics bypass");
    }

    public static void Run()
    {
        foreach (string terminal in new[] { "response-completed", "execution-failed" })
        {
            using var cancellation = new CancellationTokenSource();
            var http = new DefaultHttpContext { RequestAborted = cancellation.Token };
            var events = new List<string>();
            using var observation = new DvdRequestObservation(http, (state, ms) =>
            {
                if (ms < 0) throw new Exception("Negative elapsed time");
                events.Add(state);
            });
            observation.Start();
            observation.Finish(terminal);
            cancellation.Cancel();
            observation.Finish("response-completed");
            if (!events.SequenceEqual(new[] { "received", terminal })) throw new Exception("Duplicate terminal event");
        }
        using var aborted = new CancellationTokenSource();
        var abortedEvents = new List<string>();
        using var request = new DvdRequestObservation(new DefaultHttpContext { RequestAborted = aborted.Token }, (state, _) => abortedEvents.Add(state));
        request.Start();
        aborted.Cancel();
        request.Finish("response-completed");
        if (!abortedEvents.SequenceEqual(new[] { "received", "request-aborted" })) throw new Exception("Abort not recorded exactly once");
        using var brokenLogger = new DvdRequestObservation(new DefaultHttpContext(), (_, _) => throw new IOException("Log unavailable"));
        brokenLogger.Start();
        brokenLogger.Finish("response-completed");
        Console.WriteLine("PASS request terminal outcomes, cancellation, duplicate suppression and logging failure isolation");
    }
}
