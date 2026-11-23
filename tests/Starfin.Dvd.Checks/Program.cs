using System.Buffers.Binary;
using Starfin.Dvd;

if (args.FirstOrDefault() == "--scan-exit") { Console.Error.Write(new string('x', 10000) + "final diagnostic"); Environment.Exit(23); }
if (args.FirstOrDefault() == "--scan-sleep") { await Task.Delay(Timeout.Infinite); return; }
if (args.FirstOrDefault() == "--highlight-iso") { await MenuHighlightChecks.Scan(args); return; }
if (args.FirstOrDefault() == "--encoding-ffmpeg") { await EncodingPolicyChecks.Ffmpeg(args[1], args[2]); return; }
if (args.FirstOrDefault() == "--native-extraction") { await NativeExtractionChecks.Run(args[1], args[2], args[3]); return; }
int passed = 0;
ScannerParsingChecks.Run(Check);
await ScanProcessChecks.Run(Check);
void Check(bool condition, string name)
{
    if (!condition) throw new Exception($"FAIL: {name}");
    Console.WriteLine($"PASS: {name}"); passed++;
}
new ParserStructureChecks(Check).Run();
MenuAssetSelectionChecks.Run(Check);
MenuHighlightChecks.Run(Check);
await EncodingPolicyChecks.Run(Check);
foreach (string manifestPath in args) MenuAssetSelectionChecks.Saved(manifestPath, Check);
Console.WriteLine($"{passed} parser and asset-selection checks passed.");
