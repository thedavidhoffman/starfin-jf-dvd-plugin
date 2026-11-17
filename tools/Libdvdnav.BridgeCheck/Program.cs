using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text.Json;
using Starfin.Dvd;

// Focused bridge gate: real libdvdnav-selected blocks, no FFmpeg ISO reader.
if (args.Length != 4) throw new ArgumentException("native-dir iso ffmpeg output-dir");
Native.SetDllDirectory(Path.GetFullPath(args[0]));
Directory.CreateDirectory(args[3]);
nint handle = 0;
void Check(int result) { if (result != 1) throw new IOException(Marshal.PtrToStringUTF8(Native.dvdnav_err_to_string(handle))); }
Check(Native.dvdnav_open(out handle, args[1]));
try
{
    Check(Native.dvdnav_set_readahead_flag(handle, 0));
    Check(Native.dvdnav_set_region_mask(handle, 1));
    Check(Native.dvdnav_menu_language_select(handle, "en"));
    var block = new byte[2048];
    var trace = new List<object>();
    int sourceTitle = -1, sourcePgc = -1, blocks = 0, events = 0;
    bool selected = false;
    Process? encoder = null;
    Task<string>? errors = null;
    var watch = Stopwatch.StartNew();
    try
    {
        while (++events <= 100000 && watch.Elapsed < TimeSpan.FromSeconds(60))
        {
            Check(Native.dvdnav_get_next_block(handle, block, out int ev, out int length));
            if (ev == 13) { if (encoder != null) break; Check(Native.dvdnav_wait_skip(handle)); continue; }
            if (ev is 2 or 8) { trace.Add(new { boundary = ev }); break; }
            if (ev is not (0 or 7)) continue;
            if (ev == 7)
            {
                var pci = Native.dvdnav_get_current_nav_pci(handle);
                Check(Native.dvdnav_current_title_program(handle, out int title, out int pgc, out _));
                var nav = NavReader.ParseSector(block, unchecked((uint)Marshal.ReadInt32(pci)));
                if (!selected && nav != null && Native.dvdnav_is_domain_vts(handle) == 0)
                {
                    trace.Add(new { menuSector = nav.Sector, button = 1 });
                    Check(Native.dvdnav_button_select_and_activate(handle, pci, 1));
                    selected = true;
                    continue;
                }
                if (!selected) continue;
                if (encoder != null && (title != sourceTitle || pgc != sourcePgc))
                {
                    trace.Add(new { nextTitle = title, nextPgc = pgc, pendingSector = Marshal.ReadInt32(pci) });
                    break; // The next unit's first NAV block must be retained in the production helper.
                }
                if (encoder == null && title > 0)
                {
                    sourceTitle = title; sourcePgc = pgc;
                    var start = new ProcessStartInfo(Path.GetFullPath(args[2])) { WorkingDirectory = Path.GetFullPath(args[3]), UseShellExecute = false,
                        CreateNoWindow = true, RedirectStandardInput = true, RedirectStandardError = true };
                    string[] options = ["-hide_banner", "-loglevel", "warning", "-nostdin", "-y", "-f", "mpeg", "-i", "pipe:0",
                        "-map", "0:v:0", "-map", "0:a:0?", "-sn", "-dn", "-vf", "bwdif=mode=send_frame",
                        "-c:v", "libx264", "-preset", "fast", "-crf", "16", "-pix_fmt", "yuv420p", "-maxrate", "8000k", "-bufsize", "16000k",
                        "-fps_mode", "passthrough", "-g", "60", "-keyint_min", "1", "-force_key_frames", "expr:gte(t,n_forced*2)",
                        "-bf", "0", "-sc_threshold", "0", "-flags", "+cgop", "-c:a", "aac", "-ac", "2", "-b:a", "192k", "-ar", "48000",
                        "-f", "hls", "-hls_time", "2", "-hls_playlist_type", "event", "-hls_list_size", "0", "-start_number", "0",
                        "-hls_flags", "independent_segments+temp_file", "-hls_segment_filename", "segment-%d.ts", "index.m3u8"];
                    foreach (string option in options) start.ArgumentList.Add(option);
                    encoder = Process.Start(start) ?? throw new IOException("FFmpeg failed to start");
                    errors = encoder.StandardError.ReadToEndAsync();
                    trace.Add(new { sourceTitle, sourcePgc, input = "libdvdnav MPEG-PS blocks through stdin" });
                }
            }
            if (encoder != null) { await encoder.StandardInput.BaseStream.WriteAsync(block.AsMemory(0, length)); blocks++; }
        }
        if (encoder == null) throw new IOException("No content reached");
        encoder.StandardInput.Close();
        await encoder.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(60));
        File.WriteAllText(Path.Combine(args[3], "ffmpeg.log"), await errors!);
        trace.Add(new { encoder.ExitCode, blocks, events, elapsedMs = watch.ElapsedMilliseconds });
        File.WriteAllText(Path.Combine(args[3], "bridge.json"), JsonSerializer.Serialize(trace, new JsonSerializerOptions { WriteIndented = true }));
        if (encoder.ExitCode != 0) throw new IOException("FFmpeg failed; see ffmpeg.log");
        Console.WriteLine(JsonSerializer.Serialize(trace));
    }
    finally { if (encoder is not null) { if (!encoder.HasExited) encoder.Kill(true); encoder.Dispose(); } }
}
finally { Native.dvdnav_close(handle); }
