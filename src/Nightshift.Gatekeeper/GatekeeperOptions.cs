namespace Nightshift.Gatekeeper;

/// <summary>
/// The Gatekeeper's own configuration. Nothing here comes from a request: the allow-list, the
/// remote URL pattern and the scanner config are the operator's (ADR 0003).
/// </summary>
public sealed class GatekeeperOptions
{
    public const int DefaultMaxBundleBytes = 50 * 1024 * 1024;
    public const int DefaultMaxResultBytes = 256 * 1024;
    public const int DefaultMaxMetadataBytes = 16 * 1024;

    /// <summary>Where the service listens. Loopback by default; the gate network binds it in compose.</summary>
    public string Urls { get; set; } = "http://127.0.0.1:7171";

    /// <summary>The only repos (<c>owner/name</c>) the Gatekeeper will ever publish to.</summary>
    public IList<string> AllowedRepos { get; } = new List<string>();

    /// <summary>Remote URL for a repo; <c>{0}</c> is the validated <c>owner/name</c>.</summary>
    public string RemoteUrlTemplate { get; set; } = "https://github.com/{0}.git";

    public int MaxBundleBytes { get; set; } = DefaultMaxBundleBytes;

    public int MaxResultBytes { get; set; } = DefaultMaxResultBytes;

    /// <summary>Scratch space for clones. Defaults to a folder under the system temp directory.</summary>
    public string? WorkRoot { get; set; }

    /// <summary>The <c>gitleaks</c> executable (a name on PATH or a full path).</summary>
    public string GitleaksPath { get; set; } = "gitleaks";

    /// <summary>The oldest gitleaks the Gatekeeper will start with. Compose builds the image with exactly this version.</summary>
    public string MinGitleaksVersion { get; set; } = "8.30.1";

    /// <summary>Where the durable verdict store keeps its files. Unset means verdicts live in memory and are lost on restart.</summary>
    public string? DataDir { get; set; }

    /// <summary>The pinned scanner config. Defaults to <c>gitleaks.toml</c> next to the binaries.</summary>
    public string? GitleaksConfigPath { get; set; }

    /// <summary>Any single git command (clone, fetch, push) is killed after this long.</summary>
    public int GitTimeoutSeconds { get; set; } = 300;

    /// <summary>The shared secret the Dispatcher sends as a bearer token. Never logged.</summary>
    public string? GateKey { get; set; }

    /// <summary>The GitHub write token. Never logged, never in a git argument or URL.</summary>
    public string? WriteToken { get; set; }

    public string ResolveWorkRoot() => WorkRoot ?? Path.Combine(Path.GetTempPath(), "nightshift-gatekeeper");

    public string ResolveGitleaksConfig() => GitleaksConfigPath ?? Path.Combine(AppContext.BaseDirectory, "gitleaks.toml");

    public bool IsRepoAllowed(string repo) =>
        AllowedRepos.Any(allowed => string.Equals(allowed, repo, StringComparison.OrdinalIgnoreCase));
}
