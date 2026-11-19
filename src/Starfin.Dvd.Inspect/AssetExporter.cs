namespace Starfin.Dvd;

public static class AssetExporter
{
    public static async Task Export(DiscInspector inspector, DiscManifest manifest, string iso, string output, string ffmpeg, string helper)
    {
        string assets = Path.Combine(output, "assets");
        await using var extraction = new NativeMenuExtraction(helper, iso, assets);
        await MenuAssetProcessor.ExportAsync(inspector, manifest, output, assets, ffmpeg, Console.WriteLine,
            CancellationToken.None, extraction.ExtractAsync, inspectionLayout: true);
    }
}
