namespace Nightshift.Sandbox.Docker;

/// <summary>Where the Docker API is: <c>DOCKER_HOST</c>, or the platform's usual socket or pipe.</summary>
public static class DockerEndpoint
{
    public const string WindowsDefault = "npipe://./pipe/docker_engine";
    public const string UnixDefault = "unix:///var/run/docker.sock";

    private static readonly string[] Schemes = ["npipe", "unix", "tcp", "http", "https"];

    /// <param name="dockerHost">The value of <c>DOCKER_HOST</c>, or null/empty for the platform default.</param>
    /// <exception cref="ArgumentException">The value is not a URL with a Docker scheme (npipe, unix, tcp, http, https).</exception>
    public static Uri Resolve(string? dockerHost)
    {
        var text = string.IsNullOrWhiteSpace(dockerHost)
            ? (OperatingSystem.IsWindows() ? WindowsDefault : UnixDefault)
            : dockerHost.Trim();
        if (!Uri.TryCreate(text, UriKind.Absolute, out var uri) || !Schemes.Contains(uri.Scheme, StringComparer.Ordinal))
        {
            // The text is not echoed in full: DOCKER_HOST can carry credentials in a URL.
            throw new ArgumentException("DOCKER_HOST must be a URL with the scheme npipe, unix, tcp, http or https");
        }

        return uri;
    }

    /// <summary>The endpoint with any user info removed, for messages.</summary>
    public static string Describe(Uri endpoint)
    {
        ArgumentNullException.ThrowIfNull(endpoint);
        return endpoint.GetComponents(UriComponents.SchemeAndServer | UriComponents.Path, UriFormat.Unescaped);
    }
}
