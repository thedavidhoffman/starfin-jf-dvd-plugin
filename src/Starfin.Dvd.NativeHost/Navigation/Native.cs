using System.Runtime.InteropServices;

static class Native
{
    static Native()
    {
        NativeLibrary.SetDllImportResolver(typeof(Native).Assembly, (name, _, _) => name switch
        {
            "libdvdnav-4.dll" when OperatingSystem.IsLinux() => NativeLibrary.Load(Path.Combine(AppContext.BaseDirectory, "libdvdnav.so.4")),
            "libdvdread-8.dll" when OperatingSystem.IsLinux() => NativeLibrary.Load(Path.Combine(AppContext.BaseDirectory, "libdvdread.so.8")),
            _ => 0
        });
    }

    public static void Initialize()
    {
        if ((!OperatingSystem.IsWindows() && !OperatingSystem.IsLinux())
            || RuntimeInformation.ProcessArchitecture != Architecture.X64)
            throw new PlatformNotSupportedException("Windows x64 or Linux x64 is required.");
        if (OperatingSystem.IsWindows()) SetDllDirectory(AppContext.BaseDirectory);
    }
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] public delegate void Logger(nint context, int level, nint format, nint arguments);
    [StructLayout(LayoutKind.Sequential)] public struct LogCallbacks { public nint Log; }
    [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)] public static extern int dvdnav_open2(out nint h, nint context, ref LogCallbacks callbacks, [MarshalAs(UnmanagedType.LPUTF8Str)] string path);
    [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)] public static extern byte dvdnav_get_video_aspect(nint h);
    const string Dll = "libdvdnav-4.dll";
    [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)] public static extern int starfin_checkpoint_version();
    [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)] public static extern int starfin_checkpoint_disc_id(nint h, [Out] byte[] id);
    [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)] public static extern int starfin_checkpoint_save(nint h, [Out] byte[] buffer, int capacity, byte[] id);
    [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)] public static extern int starfin_checkpoint_restore(nint h, byte[] buffer, int length);
    [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)] public static extern long dvdnav_get_current_time(nint h);
    [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)] public static extern ushort dvdnav_audio_stream_format(nint h, byte stream);
    [DllImport("kernel32", CharSet = CharSet.Unicode, SetLastError = true)] public static extern bool SetDllDirectory(string path);
    [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)] public static extern int dvdnav_open(out nint h, [MarshalAs(UnmanagedType.LPUTF8Str)] string path);
    [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)] public static extern int dvdnav_close(nint h);
    [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)] public static extern int dvdnav_dup(out nint copy, nint source);
    [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)] public static extern int dvdnav_free_dup(nint h);
    [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)] public static extern int dvdnav_button_select(nint h, nint pci, int button);
    [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)] public static extern nint dvdnav_version();
    [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)] public static extern nint dvdnav_err_to_string(nint h);
    [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)] public static extern int dvdnav_set_readahead_flag(nint h, int flag);
    [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)] public static extern int dvdnav_set_region_mask(nint h, int mask);
    [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)] public static extern int dvdnav_menu_language_select(nint h, [MarshalAs(UnmanagedType.LPUTF8Str)] string language);
    [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)] public static extern int dvdnav_audio_language_select(nint h, [MarshalAs(UnmanagedType.LPUTF8Str)] string language);
    [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)] public static extern int dvdnav_spu_language_select(nint h, [MarshalAs(UnmanagedType.LPUTF8Str)] string language);
    [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)] public static extern int dvdnav_get_next_block(nint h, [Out] byte[] buffer, out int ev, out int len);
    [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)] public static extern int dvdnav_wait_skip(nint h);
    [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)] public static extern int dvdnav_still_skip(nint h);
    [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)] public static extern int dvdnav_menu_call(nint h, int menu);
    [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)] public static extern nint dvdnav_get_current_nav_pci(nint h);
    [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)] public static extern int dvdnav_current_title_program(nint h, out int title, out int pgc, out int program);
    [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)] public static extern int dvdnav_current_title_info(nint h, out int title, out int part);
    [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)] public static extern int dvdnav_get_current_highlight(nint h, out int button);
    [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)] public static extern int dvdnav_button_select_and_activate(nint h, nint pci, int button);
    [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)] public static extern sbyte dvdnav_is_domain_vts(nint h);
    [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)] public static extern sbyte dvdnav_is_domain_vmgm(nint h);
    [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)] public static extern sbyte dvdnav_is_domain_vtsm(nint h);
    [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)] public static extern sbyte dvdnav_get_active_audio_stream(nint h);
    [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)] public static extern sbyte dvdnav_get_active_spu_stream(nint h);
}
