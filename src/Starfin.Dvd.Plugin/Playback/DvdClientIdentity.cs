using MediaBrowser.Controller.Net;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;

namespace Starfin.Dvd.Plugin.Playback;

/// <summary>Client-supplied diagnostic labels; never used for authorization.</summary>
public sealed record DvdClientIdentity(string? DeviceId, string? DeviceName, string? Client, string? Version)
{
    public static DvdClientIdentity Unknown { get; } = new(null, null, null, null);

    public static async Task<DvdClientIdentity> ReadAsync(HttpContext context)
    {
        var authorization = context.RequestServices.GetService<IAuthorizationContext>();
        var info = authorization is null ? null : await authorization.GetAuthorizationInfo(context);
        return info is null ? Unknown : new(Clean(info.DeviceId), Clean(info.Device), Clean(info.Client), Clean(info.Version));
    }

    private static string? Clean(string? value)
    {
        if (string.IsNullOrWhiteSpace(value)) return null;
        return new string(value.Where(c => !char.IsControl(c)).Take(256).ToArray()).Trim();
    }
}
