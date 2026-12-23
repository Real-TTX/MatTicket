using MatTicket.Configuration;
using MatTicket.Logic;

namespace MatTicket.Services;

/// <summary>
/// Absolute addresses. A page uses the address of its own request. A mail is written without a request: it uses the public address of the
/// configuration, else the one of the portal settings, else the address a signed-in member of the service reached the app under. An address from
/// any other request (a visitor, the health check) is never taken: whoever sends it could choose where the links of the mails lead.
/// </summary>
public static class PublicUrl
{
    private static volatile string? _staff;

    public static string Of(HttpContext http) => $"{http.Request.Scheme}://{http.Request.Host}{http.Request.PathBase}";

    /// <summary>Called for the requests of signed-in agents and administrators.</summary>
    public static void RememberStaff(HttpContext http) => _staff = Of(http);

    public static string Base(ConfigStore config, HttpContext http)
        => config.Current.Server.PublicUrl is { Length: > 0 } configured ? configured.TrimEnd('/') : Of(http);

    /// <summary>The address for links in mails; null while none is known.</summary>
    public static string? ForMail(ConfigStore config, SettingStore settings)
    {
        if (config.Current.Server.PublicUrl is { Length: > 0 } configured && !string.IsNullOrWhiteSpace(configured))
        {
            return configured.TrimEnd('/');
        }

        var chosen = settings.Get<SiteSettings>(SettingStore.Site).PublicUrl;
        return string.IsNullOrWhiteSpace(chosen) ? _staff : chosen.TrimEnd('/');
    }
}
