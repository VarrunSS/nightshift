using System.Text.Json;
using System.Text.Json.Serialization;

namespace Nightshift.Core;

/// <summary>JSON settings shared by <see cref="ShiftInput"/> and <see cref="ShiftResult"/>: snake_case, no nulls.</summary>
public static class ShiftJson
{
    public static JsonSerializerOptions Options { get; } = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        WriteIndented = true,
    };

    public static string Serialize<T>(T value) => JsonSerializer.Serialize(value, Options);

    public static T? Deserialize<T>(string json) => JsonSerializer.Deserialize<T>(json, Options);
}
