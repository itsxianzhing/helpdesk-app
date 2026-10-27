using Microsoft.AspNetCore.Http;

namespace Helpdesk.Services;

public sealed class FrontendOriginPolicy
{
    private readonly HashSet<Origin> _allowedOrigins;

    public FrontendOriginPolicy(IEnumerable<string> allowedOrigins)
    {
        _allowedOrigins = allowedOrigins
            .Select(ParseOrigin)
            .ToHashSet();
    }

    public bool IsAllowed(HttpRequest request)
    {
        var origins = request.Headers.Origin;

        if (origins.Count != 1 || string.IsNullOrWhiteSpace(origins[0]))
            return false;

        return TryParseOrigin(origins[0]!, out var origin) &&
            _allowedOrigins.Contains(origin);
    }

    private static Origin ParseOrigin(string value)
    {
        if (!TryParseOrigin(value, out var origin))
        {
            throw new InvalidOperationException(
                $"Configured frontend origin is invalid: '{value}'.");
        }

        return origin;
    }

    private static bool TryParseOrigin(string value, out Origin origin)
    {
        origin = default;

        if (!Uri.TryCreate(value, UriKind.Absolute, out var uri) ||
            (uri.Scheme != Uri.UriSchemeHttp && uri.Scheme != Uri.UriSchemeHttps) ||
            string.IsNullOrEmpty(uri.Host) ||
            !string.IsNullOrEmpty(uri.UserInfo) ||
            (uri.AbsolutePath != string.Empty && uri.AbsolutePath != "/") ||
            !string.IsNullOrEmpty(uri.Query) ||
            !string.IsNullOrEmpty(uri.Fragment))
        {
            return false;
        }

        var port = uri.IsDefaultPort
            ? uri.Scheme.Equals(Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase)
                ? 443
                : 80
            : uri.Port;

        origin = new Origin(
            uri.Scheme.ToLowerInvariant(),
            uri.IdnHost.ToLowerInvariant(),
            port);

        return true;
    }

    private readonly record struct Origin(string Scheme, string Host, int Port);
}
