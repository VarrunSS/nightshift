using System.Globalization;
using System.Security.Cryptography;
using System.Text.RegularExpressions;

namespace Nightshift.Core;

/// <summary>Shift ids: lowercase letters, digits and dashes only, at most 64 characters.</summary>
public static partial class ShiftId
{
    /// <summary>A new id for a local shift: <c>local-20261204-153000-a1b2c3</c> (UTC time, then 6 random hex digits).</summary>
    public static string CreateLocal(DateTimeOffset now) =>
        $"local-{now.UtcDateTime.ToString("yyyyMMdd-HHmmss", CultureInfo.InvariantCulture)}-{RandomNumberGenerator.GetHexString(6, lowercase: true)}";

    public static bool IsValid(string? id) => id is not null && Valid().IsMatch(id);

    [GeneratedRegex("^[a-z0-9-]{1,64}\\z")]
    private static partial Regex Valid();
}
