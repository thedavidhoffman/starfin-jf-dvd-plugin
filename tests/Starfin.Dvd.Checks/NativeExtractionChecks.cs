using Starfin.Dvd;

static class NativeExtractionChecks
{
    public static async Task Run(string helper, string iso, string scratch)
    {
        helper = Path.GetFullPath(helper);
        iso = Path.GetFullPath(iso);
        scratch = Path.GetFullPath(scratch);
        try
        {
            await using var missing = new NativeMenuExtraction(helper + ".missing", iso, scratch);
            throw new Exception("Missing helper was accepted.");
        }
        catch (IOException e) when (e.Message.Contains("helper is unavailable", StringComparison.Ordinal)) { }
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        await using var extraction = new NativeMenuExtraction(helper, iso, scratch);
        var asset = new MenuAsset { Id = "wrapper-check", SourceFile = "VTS_01_0.VOB",
            TitleSet = 1, FirstSector = 0, LastSector = 0, Seconds = 10 };
        string destination = Path.Combine(scratch, "wrapper-menu.vob");
        await extraction.ExtractAsync(asset, destination, timeout.Token);
        byte[] data = await File.ReadAllBytesAsync(destination, timeout.Token);
        if (data.Length != 2048 || !data.AsSpan(0, 4).SequenceEqual(new byte[] { 0, 0, 1, 0xba }))
            throw new Exception("Scanner wrapper did not extract a complete DVD MPEG pack.");
        Console.WriteLine("PASS scanner extraction wrapper launches the packaged helper and extracts a menu sector; missing helper rejected");
    }
}
