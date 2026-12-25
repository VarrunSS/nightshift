namespace Nightshift.Core.Config;

/// <summary>Who may label an issue for a repo, and so which kind of workbench may run its shifts.</summary>
public enum RepoTrust
{
    /// <summary>Anyone's issues may arrive: the agent must run isolated in a sandbox (the default).</summary>
    Sandbox,

    /// <summary>Only the owner's issues arrive: host mode is acceptable (ADR 0005).</summary>
    Owner,
}

public sealed record LimitsConfig(int Global, int PerRepo, int PerAccount);

public sealed record PollerRepo(string Name, string Base, string Workbench, RepoTrust Trust);

public sealed record PollerConfig(string Cron, IReadOnlyList<PollerRepo> Repos);

/// <summary>One workbench profile from <c>nightshift.yml</c>. Names of credentials only, never values.</summary>
/// <param name="Internal">The workbench's network has no route out (but a shift's container can still reach others on it).</param>
/// <param name="NoNetwork">
/// <c>network: none</c>: the container joins no network at all, only its own loopback. For a workbench that runs no agent and must not be able to
/// open a connection to anything (the eval judge, ADR 0006). Implies <see cref="Internal"/>.
/// </param>
/// <param name="Model">What the agent CLI gets as its model: a full name or an alias. Null leaves the choice to the CLI.</param>
public sealed record WorkbenchProfile(
    string Name,
    string Agent,
    string? Auth,
    IReadOnlyList<string> Credentials,
    string Image,
    IReadOnlyList<string>? Command,
    long MemoryBytes,
    double Cpus,
    int Pids,
    long WorkspaceBytes,
    TimeSpan Timeout,
    bool Internal,
    string? UnusableReason,
    bool NoNetwork = false,
    string? Model = null)
{
    public const string AgentClaudeCode = "claude-code";
    public const string AgentNone = "none";

    public bool Usable => UnusableReason is null;

    /// <summary>
    /// The account a shift on this workbench spends, for the per-account cap and rate-limit pauses:
    /// the model credential for an agent workbench, or the workbench's own name when no agent runs.
    /// </summary>
    public string Account => Agent switch
    {
        AgentClaudeCode when Auth == AuthModes.ApiKey => "ANTHROPIC_API_KEY",
        AgentClaudeCode => "CLAUDE_CODE_OAUTH_TOKEN",
        _ => $"none:{Name}",
    };
}

/// <summary>The platform configuration: <c>nightshift.yml</c>, owned by whoever runs Nightshift.</summary>
public sealed record PlatformConfig(
    LimitsConfig Limits,
    PollerConfig Poller,
    IReadOnlyDictionary<string, string> Credentials,
    IReadOnlyDictionary<string, WorkbenchProfile> Workbenches)
{
    public const string FileName = "nightshift.yml";

    /// <summary>The credential names that belong to the trusted services and never to a workbench.</summary>
    public static IReadOnlyList<string> ReservedCredentials { get; } =
        [
            "NIGHTSHIFT_GITHUB_READ_TOKEN",
            "NIGHTSHIFT_GITHUB_WRITE_TOKEN",
            "NIGHTSHIFT_GATE_KEY",
            WebhookSecretName,
            DashboardTokenName,
        ];

    /// <summary>The credential the Api verifies webhook signatures with (slice 5).</summary>
    public const string WebhookSecretName = "NIGHTSHIFT_WEBHOOK_SECRET";

    /// <summary>The per-install token the Api's dashboard listener requires (slice 5).</summary>
    public const string DashboardTokenName = "NIGHTSHIFT_DASHBOARD_TOKEN";

    public PollerRepo? FindRepo(string repo) =>
        Poller.Repos.FirstOrDefault(r => string.Equals(r.Name, repo, StringComparison.OrdinalIgnoreCase));

    /// <exception cref="PlatformConfigException">The file cannot be read or is not valid.</exception>
    public static PlatformConfig Load(string path)
    {
        ArgumentNullException.ThrowIfNull(path);
        string text;
        try
        {
            text = File.ReadAllText(path);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            throw new PlatformConfigException([$"could not read {path}: {e.Message}"]);
        }

        return Parse(text);
    }

    /// <exception cref="PlatformConfigException">The text is not valid; every problem found is listed.</exception>
    public static PlatformConfig Parse(string yaml) => PlatformConfigParser.Parse(yaml);
}

/// <summary>An invalid <c>nightshift.yml</c>. Carries every problem so the owner can fix the file in one pass.</summary>
public sealed class PlatformConfigException : Exception
{
    public PlatformConfigException(IReadOnlyList<string> problems)
        : base(problems.Count == 1
            ? $"nightshift.yml: {problems[0]}"
            : $"nightshift.yml has {problems.Count} problems: {string.Join("; ", problems)}")
    {
        Problems = problems;
    }

    public PlatformConfigException()
        : this(["the platform config is invalid"])
    {
    }

    public PlatformConfigException(string message)
        : this([message])
    {
    }

    public PlatformConfigException(string message, Exception innerException)
        : base(message, innerException)
    {
        Problems = [message];
    }

    public IReadOnlyList<string> Problems { get; } = [];
}
