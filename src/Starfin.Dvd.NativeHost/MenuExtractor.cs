using System.Runtime.InteropServices;
using System.Text.Json;

// Scanner-only process mode. Keep native DVD reading outside the Jellyfin process.
static class MenuExtractor
{
    public static async Task<int> Run(string iso, string directory)
    {
        nint disc = 0;
        Native.Logger logger = (_, level, format, _) => Console.Error.WriteLine($"libdvdread[{level}]: {Marshal.PtrToStringUTF8(format)}");
        try
        {
            if (!OperatingSystem.IsWindows() || !Environment.Is64BitProcess) throw new PlatformNotSupportedException("Windows x64 is required.");
            Native.SetDllDirectory(AppContext.BaseDirectory);
            directory = Path.GetFullPath(directory);
            Directory.CreateDirectory(directory);
            var callbacks = new Native.LogCallbacks { Log = Marshal.GetFunctionPointerForDelegate(logger) };
            disc = DVDOpen2(0, ref callbacks, iso);
            if (disc == 0) throw new IOException("Native DVD reader could not open the ISO.");
            while (await Console.In.ReadLineAsync() is string line)
            {
                try
                {
                    using var request = JsonDocument.Parse(line);
                    var value = request.RootElement;
                    int title = value.GetProperty("titleSet").GetInt32();
                    int first = value.GetProperty("firstSector").GetInt32();
                    int last = value.GetProperty("lastSector").GetInt32();
                    string name = value.GetProperty("fileName").GetString()!;
                    if (title is < 0 or > 99 || first < 0 || last < first || string.IsNullOrWhiteSpace(name)
                        || Path.GetFileName(name) != name || name.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0 || !name.EndsWith(".vob", StringComparison.Ordinal))
                        throw new IOException("Invalid menu extraction request.");
                    string destination = Path.Combine(directory, name);
                    Extract(disc, title, first, last, destination);
                    Console.WriteLine(JsonSerializer.Serialize(new { ok = true }));
                }
                catch (Exception e) { Console.WriteLine(JsonSerializer.Serialize(new { ok = false, error = e.Message })); }
            }
            return 0;
        }
        catch (Exception e) { Console.Error.WriteLine(e.Message); return 1; }
        finally { if (disc != 0) DVDClose(disc); GC.KeepAlive(logger); }
    }

    private static void Extract(nint disc, int title, int first, int last, string destination)
    {
        nint file = DVDOpenFile(disc, title, 2); // DVD_READ_MENU_VOBS, including VMG when title is zero.
        if (file == 0) throw new IOException("Native DVD reader could not open the menu VOB.");
        try
        {
            long length = DVDFileSize(file);
            if (last >= length) throw new IOException("Menu sector range exceeds the VOB.");
            using var output = new FileStream(destination, FileMode.Create, FileAccess.Write, FileShare.None);
            var buffer = new byte[64 * 2048];
            for (long sector = first; sector <= last;)
            {
                int count = (int)Math.Min(64, last - sector + 1);
                if (DVDReadBlocks(file, checked((int)sector), (nuint)count, buffer) != count)
                    throw new IOException("Native DVD reader returned an incomplete menu sector range.");
                output.Write(buffer, 0, count * 2048);
                sector += count;
            }
        }
        catch { if (File.Exists(destination)) File.Delete(destination); throw; }
        finally { DVDCloseFile(file); }
    }

    private const string Dll = "libdvdread-8.dll";
    [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)] private static extern nint DVDOpen2(nint context, ref Native.LogCallbacks callbacks, [MarshalAs(UnmanagedType.LPUTF8Str)] string path);
    [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)] private static extern void DVDClose(nint disc);
    [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)] private static extern nint DVDOpenFile(nint disc, int title, int domain);
    [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)] private static extern void DVDCloseFile(nint file);
    [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)] private static extern nint DVDFileSize(nint file);
    [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)] private static extern nint DVDReadBlocks(nint file, int offset, nuint count, [Out] byte[] buffer);
}
