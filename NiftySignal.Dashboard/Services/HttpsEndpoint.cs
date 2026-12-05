using Microsoft.Extensions.Configuration;

namespace NiftySignal.Dashboard.Services;

/// <summary>
/// NSE Improvement Plan 7.7. The Dashboard is served on plain http://localhost:5210 (the screenshot renderer and the local proxy use it). Calling UseHttpsRedirection with no HTTPS endpoint
/// makes ASP.NET Core log "Failed to determine the https port for redirect" on EVERY request. The redirect is therefore enabled only when an HTTPS endpoint, or an explicitly configured HTTPS port, exists:
/// a deployment that does terminate TLS here keeps the redirect, and nothing about transport security is weakened where HTTPS exists.
/// </summary>
public static class HttpsEndpoint
{
    public static bool IsConfigured(IConfiguration configuration)
    {
        bool Https(string? urls) => urls is not null && urls.Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).Any(u => u.StartsWith("https://", StringComparison.OrdinalIgnoreCase));
        if (Https(configuration["urls"]) || Https(configuration["Urls"]) || Https(configuration["ASPNETCORE_URLS"])) return true;
        if (!string.IsNullOrWhiteSpace(configuration["HTTPS_PORT"]) || !string.IsNullOrWhiteSpace(configuration["HTTPS_PORTS"]) || !string.IsNullOrWhiteSpace(configuration["ASPNETCORE_HTTPS_PORT"]) || !string.IsNullOrWhiteSpace(configuration["ASPNETCORE_HTTPS_PORTS"])) return true;
        return configuration.GetSection("Kestrel:Endpoints").GetChildren().Any(e => Https(e["Url"]));
    }
}
