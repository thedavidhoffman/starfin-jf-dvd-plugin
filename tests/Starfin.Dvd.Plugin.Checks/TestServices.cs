using System.Reflection;
public class TestPaths : DispatchProxy
{
    public string Root { get; set; } = "";
    protected override object? Invoke(MethodInfo? targetMethod, object?[]? args) => targetMethod?.Name is "get_TempDirectory" or "get_DataPath" or "get_CachePath" or "get_PluginsPath" or "get_PluginConfigurationsPath"
        ? Root : throw new NotSupportedException(targetMethod?.Name);
}

public class TestEncoder : DispatchProxy
{
    public string EncoderPath { get; set; } = Path.GetFullPath("tools/ffmpeg/win-x64/ffmpeg.exe");
    protected override object? Invoke(MethodInfo? method, object?[]? args) => method?.Name == "get_EncoderPath"
        ? EncoderPath : throw new NotSupportedException(method?.Name);
}

public class TestEncodingConfiguration : DispatchProxy
{
    public MediaBrowser.Model.Configuration.EncodingOptions Options { get; set; } = new();
    protected override object? Invoke(MethodInfo? method, object?[]? args) => method?.Name == "GetConfiguration" && (string?)args?[0] == "encoding"
        ? Options : throw new NotSupportedException(method?.Name);
}
