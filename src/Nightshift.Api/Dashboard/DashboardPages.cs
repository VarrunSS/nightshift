using Microsoft.AspNetCore.StaticFiles;
using Microsoft.Extensions.FileProviders;

namespace Nightshift.Api.Dashboard;

/// <summary>
/// Serves the built Angular app from <c>Api:DashboardDir</c> on the dashboard listener: a file if the path names one, else
/// <c>index.html</c> for a path with no extension (the app's own routes). Pages hold no data, so they need no token (the
/// <see cref="DashboardGuard"/> still checks <c>Host</c> first); everything under <c>/api/</c> keeps it. A response from here
/// gets the page CSP instead of the strict one. Only <c>GET</c> and <c>HEAD</c>; nothing else is served and no directory is listed.
/// </summary>
public sealed class DashboardPages : IDisposable
{
    private static readonly FileExtensionContentTypeProvider ContentTypes = new();
    private readonly PhysicalFileProvider? _files;

    public DashboardPages(ApiOptions options)
    {
        // A missing directory is reported by ApiStartupCheck; here it only means there are no pages.
        if (options.DashboardDir.Length > 0 && Directory.Exists(options.DashboardDir))
        {
            _files = new PhysicalFileProvider(Path.GetFullPath(options.DashboardDir));
        }
    }

    public void Dispose() => _files?.Dispose();

    public async Task HandleAsync(HttpContext http)
    {
        var request = http.Request;
        var get = HttpMethods.IsGet(request.Method);
        if (_files is null || !(get || HttpMethods.IsHead(request.Method)) || DashboardGuard.IsApiPath(request.Path))
        {
            http.Response.StatusCode = StatusCodes.Status404NotFound;
            return;
        }

        var name = (request.Path.Value ?? "/").TrimStart('/');
        var file = name.Length == 0 ? null : _files.GetFileInfo(name);
        if (file is null || !file.Exists || file.IsDirectory)
        {
            // A path with an extension that is not a file is a missing asset, not an app route.
            file = name.Length == 0 || !Path.HasExtension(name) ? _files.GetFileInfo("index.html") : null;
        }

        if (file is null || !file.Exists || !ContentTypes.TryGetContentType(file.Name, out var contentType))
        {
            http.Response.StatusCode = StatusCodes.Status404NotFound;
            return;
        }

        http.Items[SecurityHeaders.CspItem] = SecurityHeaders.PageCsp;
        http.Response.StatusCode = StatusCodes.Status200OK;
        http.Response.ContentType = contentType + (contentType.StartsWith("text/", StringComparison.Ordinal) ? "; charset=utf-8" : string.Empty);
        http.Response.ContentLength = file.Length;
        if (get)
        {
            await http.Response.SendFileAsync(file, http.RequestAborted);
        }
    }
}
