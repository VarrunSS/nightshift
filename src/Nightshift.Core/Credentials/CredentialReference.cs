using System.Text.RegularExpressions;

namespace Nightshift.Core.Credentials;

/// <summary>
/// A pointer to a secret, never the secret itself: <c>env:NAME</c>, <c>file:/path</c> or
/// <c>user-secrets:KEY</c> (ADR 0004).
/// </summary>
public sealed partial record CredentialReference(string Scheme, string Target)
{
    public const string Env = "env";
    public const string File = "file";
    public const string UserSecrets = "user-secrets";

    public override string ToString() => $"{Scheme}:{Target}";

    /// <summary>
    /// Parses a reference. <paramref name="error"/> never repeats the text it was given, because a
    /// mistake in nightshift.yml may be a secret pasted where a reference belongs.
    /// </summary>
    public static bool TryParse(string? text, out CredentialReference? reference, out string? error)
    {
        reference = null;
        error = null;
        if (string.IsNullOrWhiteSpace(text))
        {
            error = "a reference is required: env:NAME, file:/path or user-secrets:KEY";
            return false;
        }

        var colon = text.IndexOf(':', StringComparison.Ordinal);
        var scheme = colon < 0 ? string.Empty : text[..colon];
        var target = colon < 0 ? string.Empty : text[(colon + 1)..];
        switch (scheme)
        {
            case Env when EnvName().IsMatch(target):
            case UserSecrets when SecretKey().IsMatch(target):
                reference = new CredentialReference(scheme, target);
                return true;
            case File when target.Length > 0 && target.Length <= 1024 && !target.Any(char.IsControl):
                reference = new CredentialReference(scheme, target);
                return true;
            default:
                error = "not a valid reference; use env:NAME, file:/path or user-secrets:KEY (never put the value here)";
                return false;
        }
    }

    [GeneratedRegex("^[A-Za-z_][A-Za-z0-9_]{0,127}\\z")]
    private static partial Regex EnvName();

    [GeneratedRegex("^[A-Za-z0-9_.:-]{1,128}\\z")]
    private static partial Regex SecretKey();
}
