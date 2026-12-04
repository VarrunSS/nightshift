namespace Nightshift.Core;

/// <summary>The auth modes an agent adapter can run in. Mirrors the agent host.</summary>
public static class AuthModes
{
    public const string Subscription = "subscription";
    public const string ApiKey = "api-key";
    public const string HostLogin = "host-login";
}

public sealed record IssueInput(int Number, string Title, string Body);

/// <summary>
/// The contract written to <c>input.json</c> and read, strictly, by the agent host. Serialised
/// with snake_case names (see <see cref="ShiftJson"/>). Everything in it is untrusted by the host.
/// </summary>
public sealed record ShiftInput(
    string ShiftId,
    string Repo,
    string BaseRef,
    string BaseSha,
    IssueInput Issue,
    IReadOnlyDictionary<string, string> Commands,
    string Adapter,
    string Auth,
    int MaxRehearsals)
{
    public const string DefaultAdapter = "claude-code";
    public const int DefaultMaxRehearsals = 3;
}
