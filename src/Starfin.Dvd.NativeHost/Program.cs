using System.Text.Json;

if (args.Length != 1) return 2;
using var config = JsonDocument.Parse(File.ReadAllText(args[0]));
using var engine = new DvdEngine(config.RootElement);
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
