using Starfin.Dvd.Plugin.Controllers;
using MediaBrowser.Common.Configuration;
using MediaBrowser.Model.Serialization;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Starfin.Dvd.Plugin;
using Starfin.Dvd.Plugin.Configuration;

static class PlaybackDiagnosticsSettingsChecks
{
    public static void Run(IApplicationPaths paths)
    {
        var serializer = new Xml();
        var plugin = new Plugin(paths, serializer);
        if (plugin.Configuration.EnablePlaybackDiagnostics) throw new Exception("Diagnostics must default off");
        var controller = new ConfigurationController(null!) { ControllerContext = new() { HttpContext = new DefaultHttpContext() } };
        controller.SetPlaybackDiagnostics(new(true));
        if (!plugin.Configuration.EnablePlaybackDiagnostics) throw new Exception("Toggle did not apply immediately");
        plugin = new Plugin(paths, serializer);
        if (!plugin.Configuration.EnablePlaybackDiagnostics) throw new Exception("Toggle did not persist");
        serializer.Fail = true;
        try { controller.SetPlaybackDiagnostics(new(false)); throw new Exception("Expected save failure"); }
        catch (IOException) { }
        if (!plugin.Configuration.EnablePlaybackDiagnostics) throw new Exception("Failed save changed live diagnostics");
        serializer.Fail = false;
        controller.SetPlaybackDiagnostics(new(false));
        if (((ConfigurationController.DiagnosticsSettings)((JsonResult)controller.PlaybackDiagnostics()).Value!).Enabled)
            throw new Exception("Toggle did not disable");
        Console.WriteLine("PASS playback diagnostics default, persistence, live changes and failed-save rollback");
    }
    private sealed class Xml : IXmlSerializer
    {
        public bool Fail;
        public object DeserializeFromStream(Type type, Stream stream) => new System.Xml.Serialization.XmlSerializer(type).Deserialize(stream)!;
        public void SerializeToStream(object obj, Stream stream) => new System.Xml.Serialization.XmlSerializer(obj.GetType()).Serialize(stream, obj);
        public void SerializeToFile(object obj, string file) { if (Fail) throw new IOException("Injected save failure"); using var stream = File.Create(file); SerializeToStream(obj, stream); }
        public object DeserializeFromFile(Type type, string file) { using var stream = File.OpenRead(file); return DeserializeFromStream(type, stream); }
        public object DeserializeFromBytes(Type type, byte[] buffer) { using var stream = new MemoryStream(buffer); return DeserializeFromStream(type, stream); }
    }
}
