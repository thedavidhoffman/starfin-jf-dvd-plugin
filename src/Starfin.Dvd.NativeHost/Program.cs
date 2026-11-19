using System.Text.Json;

if (args.Length == 3 && args[0] == "--extract-menus")
    return await MenuExtractor.Run(args[1], args[2]);

if (args.Length != 1) return 2;
using var config = JsonDocument.Parse(File.ReadAllText(args[0]));
DvdEngine created;
try { created = new DvdEngine(config.RootElement); }
catch (Exception e)
{
    // Constructor failures must produce a terminal snapshot, not an unhandled
    // exception/debug dialog or a client waiting on a silent helper exit.
    Console.Out.WriteLine(JsonSerializer.Serialize(new { state = "failed", generation = 1,
        error = e.Message, errorCode = config.RootElement.TryGetProperty("resume", out var resume) && resume.ValueKind == JsonValueKind.Object ? "resume-unavailable" : "native-start-failed" }));
    return 1;
}
using var engine = created;
while (await Console.In.ReadLineAsync() is string line)
{
    try
    {
        using var command = JsonDocument.Parse(line);
        await engine.Command(command.RootElement);
    }
    catch (Exception e) { engine.Failure(e.Message); }
}
return 0;
