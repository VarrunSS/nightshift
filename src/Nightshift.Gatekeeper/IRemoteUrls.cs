namespace Nightshift.Gatekeeper;

/// <summary>Where a repo lives. The seam that lets tests use local <c>file://</c> bare repos.</summary>
public interface IRemoteUrls
{
    /// <summary>The clone and push URL for a repo that has already passed the id and allow-list checks.</summary>
    string UrlFor(string repo);
}

/// <summary>Formats <see cref="GatekeeperOptions.RemoteUrlTemplate"/> with the repo name.</summary>
public sealed class ConfiguredRemoteUrls(GatekeeperOptions options) : IRemoteUrls
{
    public string UrlFor(string repo) =>
        string.Format(System.Globalization.CultureInfo.InvariantCulture, options.RemoteUrlTemplate, repo);
}
