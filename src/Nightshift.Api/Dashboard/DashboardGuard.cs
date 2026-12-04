using System.Net.Mime;
using System.Security.Cryptography;
using System.Text;
using Microsoft.Net.Http.Headers;

namespace Nightshift.Api.Dashboard;

/// <summary>
/// The guard in front of every dashboard route (ADR 0003, amendment 7), in this order:
/// <list type="number">
/// <item><c>/livez</c> answers 200 to anyone (compose's healthcheck has no Host header and no token).</item>
/// <item>The <c>Host</c> header must be on the allow-list (<c>127.0.0.1:&lt;port&gt;</c>, <c>localhost:&lt;port&gt;</c> by default), or the
/// answer is 421. A page on another site that rebinds its DNS name to 127.0.0.1 sends its own name as <c>Host</c>.</item>
/// <item>A <c>Authorization: Bearer</c> token equal to <c>NIGHTSHIFT_DASHBOARD_TOKEN</c>, compared in constant time, or 401. There are
/// no cookies, so a browser never attaches it by itself; the token in a query string is not accepted.</item>
/// <item>A request that can change state (anything but GET, HEAD and OPTIONS) must be <c>application/json</c>, or 415. An HTML form
/// cannot send that without a CORS preflight, and there is no CORS here to approve one.</item>
/// </list>
/// There is no CORS middleware at all: a browser's preflight gets no <c>Access-Control-Allow-*</c> header.
/// </summary>
public sealed class DashboardGuard(RequestDelegate next, ApiOptions options, ApiSecrets secrets)
{
    private readonly HashSet<string> _hosts = new(options.EffectiveDashboardHosts(), StringComparer.OrdinalIgnoreCase);
    private readonly byte[]? _expected = secrets.DashboardToken is { } token ? SHA256.HashData(Encoding.UTF8.GetBytes(token)) : null;

    public async Task InvokeAsync(HttpContext http)
    {
        var request = http.Request;
        if (string.Equals(request.Path.Value, "/livez", StringComparison.Ordinal) && (HttpMethods.IsGet(request.Method) || HttpMethods.IsHead(request.Method)))
        {
            http.Response.StatusCode = StatusCodes.Status200OK;
            return;
        }

        if (!request.Host.HasValue || !_hosts.Contains(request.Host.Value))
        {
            http.Response.StatusCode = StatusCodes.Status421MisdirectedRequest;
            return;
        }

        // No token configured is only possible in Development (the Api will not start without one elsewhere).
        if (_expected is not null && !HasValidToken(request.Headers.Authorization.ToString()))
        {
            http.Response.StatusCode = StatusCodes.Status401Unauthorized;
            http.Response.Headers.WWWAuthenticate = "Bearer";
            return;
        }

        if (!IsSafeMethod(request.Method) && !IsJson(request.ContentType))
        {
            http.Response.StatusCode = StatusCodes.Status415UnsupportedMediaType;
            return;
        }

        await next(http);
    }

    private bool HasValidToken(string header)
    {
        const string Scheme = "Bearer ";
        if (!header.StartsWith(Scheme, StringComparison.OrdinalIgnoreCase) || _expected is null)
        {
            return false;
        }

        // Hash both sides so the comparison does not depend on the length of the guess.
        var given = SHA256.HashData(Encoding.UTF8.GetBytes(header[Scheme.Length..].Trim()));
        return CryptographicOperations.FixedTimeEquals(given, _expected);
    }

    private static bool IsSafeMethod(string method) =>
        HttpMethods.IsGet(method) || HttpMethods.IsHead(method) || HttpMethods.IsOptions(method);

    private static bool IsJson(string? contentType) =>
        MediaTypeHeaderValue.TryParse(contentType, out var parsed)
        && string.Equals(parsed.MediaType.Value, MediaTypeNames.Application.Json, StringComparison.OrdinalIgnoreCase);
}

/// <summary>
/// Headers on every response from either listener: no sniffing, no referrer, no framing, no caching, and a CSP that allows
/// nothing, which suits JSON and any HTML error page. Slice 6, which serves the dashboard's own pages, loosens the CSP
/// for those pages only, to the dashboard's own origin.
/// </summary>
public sealed class SecurityHeaders(RequestDelegate next)
{
    public const string StrictCsp = "default-src 'none'; frame-ancestors 'none'; base-uri 'none'; form-action 'none'";

    public Task InvokeAsync(HttpContext http)
    {
        http.Response.OnStarting(static state =>
        {
            var headers = ((HttpContext)state).Response.Headers;
            headers.XContentTypeOptions = "nosniff";
            headers["Referrer-Policy"] = "no-referrer";
            headers["Content-Security-Policy"] = StrictCsp;
            headers.XFrameOptions = "DENY";
            headers["Cross-Origin-Resource-Policy"] = "same-origin";
            headers.CacheControl = "no-store";
            return Task.CompletedTask;
        }, http);
        return next(http);
    }
}
