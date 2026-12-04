using System.Security.Cryptography;
using System.Text.RegularExpressions;

namespace Nightshift.Api.Webhook;

/// <summary>GitHub's <c>X-Hub-Signature-256</c>: <c>sha256=</c> and the hex HMAC-SHA256 of the raw request body.</summary>
public static partial class WebhookSignature
{
    public const string Prefix = "sha256=";

    /// <summary>The header value for a body. Used by tests and by <c>gh webhook forward</c>-style tooling to sign.</summary>
    public static string Compute(byte[] secret, ReadOnlySpan<byte> body) =>
        Prefix + Convert.ToHexStringLower(HMACSHA256.HashData(secret, body));

    /// <summary>
    /// True when the header is a well-formed <c>sha256=</c> signature that equals the HMAC of exactly these bytes, compared in
    /// constant time. It is the raw bytes that are signed: re-serialised JSON does not verify.
    /// </summary>
    public static bool IsValid(string? header, byte[] secret, ReadOnlySpan<byte> body)
    {
        if (secret.Length == 0 || header is null || !Shape().IsMatch(header))
        {
            return false;
        }

        var given = Convert.FromHexString(header.AsSpan(Prefix.Length));
        var expected = HMACSHA256.HashData(secret, body);
        return CryptographicOperations.FixedTimeEquals(given, expected);
    }

    [GeneratedRegex(@"^sha256=[0-9a-fA-F]{64}\z", RegexOptions.CultureInvariant)]
    private static partial Regex Shape();
}
