namespace Nightshift.Core.Credentials;

/// <summary>Replaces every known secret value in a text with a marker.</summary>
public sealed class SecretScrubber
{
    public const int MinSecretLength = 8;
    public const string Marker = "[redacted]";

    private readonly string[] _secrets;

    public SecretScrubber(IEnumerable<string> secrets)
    {
        ArgumentNullException.ThrowIfNull(secrets);
        // Longest first, so a secret that contains another is replaced whole.
        _secrets = [.. secrets.Where(s => s.Length >= MinSecretLength).Distinct(StringComparer.Ordinal).OrderByDescending(s => s.Length)];
    }

    public static SecretScrubber Empty { get; } = new([]);

    public string Scrub(string text)
    {
        ArgumentNullException.ThrowIfNull(text);
        foreach (var secret in _secrets)
        {
            text = text.Replace(secret, Marker, StringComparison.Ordinal);
        }

        return text;
    }
}
