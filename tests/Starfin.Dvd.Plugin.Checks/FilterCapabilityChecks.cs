using Starfin.Dvd.Plugin.Configuration;
using System.Diagnostics;
using System.Text.Json;
using Starfin.Dvd.Plugin;

static class FilterCapabilityChecks
{
    internal static async Task Child(string mode)
    {
        if (mode is "timeout" or "shutdown") { await Task.Delay(30000); return; }
        if (mode == "vulkan") { Console.Error.WriteLine("Vulkan: no physical devices"); Environment.ExitCode = 2; return; }
        await Console.OpenStandardInput().CopyToAsync(Stream.Null);
        Console.Error.Write(new string('x', 12000) + "diagnostic-tail");
        await Console.OpenStandardOutput().WriteAsync(new byte[mode == "success" ? 2 * FilterRenderProbe.FrameBytes : 4]);
    }

    internal static async Task<DvdFilterCapabilities> Ready()
    {
        var service = new DvdFilterCapabilities(_ => Task.FromResult(new FilterProbeResult(true, "Video filters are available.", "fixture")), _ => { }, TimeProvider.System);
        await Completed(service);
        return service;
    }
    internal static async Task<DvdVideoFilterCapability> Completed(DvdFilterCapabilities service)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        while (true)
        {
            var value = service.GetStatus();
            if (value.State != "checking") return value;
            await Task.Delay(10, timeout.Token);
        }
    }
    internal static async Task Run()
    {
        void Check(bool value, string message) { if (!value) throw new Exception(message); }
        string missingRuntime = Path.Combine(Path.GetTempPath(), "missing-filter-runtime-" + Guid.NewGuid().ToString("N"));
        var missingLayout = await FilterRenderProbe.RunRuntimeAsync(missingRuntime, default);
        Check(!missingLayout.Available && missingLayout.Diagnostic.EndsWith(Path.Combine(missingRuntime, Starfin.Dvd.DvdFilterCatalog.Get("grain").Path), StringComparison.Ordinal),
            "Capability probe resolves the same preset layout as playback, not the removed cycle folder");
        var clock = new Clock(); int calls = 0;
        var answer = new TaskCompletionSource<FilterProbeResult>(TaskCreationOptions.RunContinuationsAsynchronously);
        using var cache = new DvdFilterCapabilities(_ => { Interlocked.Increment(ref calls); return answer.Task; }, _ => { }, clock);
        var statuses = await Task.WhenAll(Enumerable.Range(0, 30).Select(_ => Task.Run(cache.GetStatus)));
        Check(statuses.All(x => x.State == "checking" && x.CheckedAtUtc is null), "Requests return checking without waiting");
        var json = JsonSerializer.Serialize(statuses[0], new JsonSerializerOptions { DefaultIgnoreCondition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull });
        Check(json.Contains("\"checkedAtUtc\":null") && !json.Contains("reasonCode"), "Explicit shared wire shape");
        answer.SetResult(new(false, "Unavailable", "fixture"));
        var failed = await Completed(cache);
        Check(calls == 1 && failed.CheckedAtUtc == clock.GetUtcNow(), "Concurrent discovery runs once and records completion time");
        clock.Now += TimeSpan.FromMinutes(4);
        Check(cache.GetStatus() == failed && calls == 1, "Failures are cached");
        answer = new(TaskCreationOptions.RunContinuationsAsynchronously);
        clock.Now += TimeSpan.FromMinutes(2);
        Check(cache.GetStatus().State == "checking", "Expired failure triggers background retry");
        answer.SetResult(new(true, "Available", "fixture"));
        await Completed(cache);
        clock.Now += TimeSpan.FromDays(10);
        Check(cache.GetStatus().State == "available" && calls == 2, "Recovery stays cached until restart");

        var never = new DvdFilterCapabilities(async token => { await Task.Delay(30000, token); return new(true, "", ""); }, _ => { }, clock);
        never.GetStatus(); await never.StopAsync(default);
        Check(never.GetStatus().State == "unavailable", "Shutdown cancels pending discovery"); never.Dispose(); never.Dispose();

        var missing = await FilterRenderProbe.RunAsync("nonexistent-filter-executable", "nonexistent-preset", default);
        Check(!missing.Available && missing.Message.Contains("missing"), "Missing runtime produces unavailable");
        var launch = await FilterRenderProbe.RunProcessAsync(new ProcessStartInfo("nonexistent-filter-executable"), default, TimeSpan.FromSeconds(2));
        Check(!launch.Available, "Launch failures do not escape discovery");
        foreach (string mode in new[] { "success", "vulkan", "malformed", "timeout", "shutdown" })
        {
            var start = new ProcessStartInfo("dotnet");
            start.ArgumentList.Add(typeof(FilterCapabilityChecks).Assembly.Location);
            start.ArgumentList.Add("--filter-probe-child"); start.ArgumentList.Add(mode);
            using var stop = new CancellationTokenSource();
            if (mode == "shutdown") stop.CancelAfter(250);
            var watch = Stopwatch.StartNew();
            try
            {
                var result = await FilterRenderProbe.RunProcessAsync(start, stop.Token, TimeSpan.FromSeconds(mode == "timeout" ? 1 : 5));
                Check(result.Available == (mode == "success"), "Probe outcome: " + mode);
                if (mode == "success") Check(result.Diagnostic.Contains("diagnostic-tail") && result.Diagnostic.Length < 4000, "Stderr drains fully and retains a bounded tail");
                if (mode == "vulkan") Check(result.Message.Contains("Vulkan"), "Vulkan error has a friendly explanation");
                if (mode == "timeout") Check(watch.Elapsed < TimeSpan.FromSeconds(4), "Hung renderer is bounded and terminated");
                Check(mode != "shutdown", "Shutdown must cancel");
            }
            catch (OperationCanceledException) when (mode == "shutdown") { }
        }
        Console.WriteLine("PASS filter capability cache, recovery, concurrency, render outcomes, timeout and shutdown");
    }

    internal static async Task Measure(string executable, string preset, bool expected)
    {
        var watch = Stopwatch.StartNew();
        var result = await FilterRenderProbe.RunAsync(Path.GetFullPath(executable), Path.GetFullPath(preset), default);
        Console.WriteLine($"Real filter probe: available={result.Available}; elapsedMs={watch.ElapsedMilliseconds}; {result.Diagnostic}");
        if (result.Available != expected) throw new Exception(result.Message);
    }
    private sealed class Clock : TimeProvider
    {
        public DateTimeOffset Now = DateTimeOffset.UtcNow;
        public override DateTimeOffset GetUtcNow() => Now;
    }
}
