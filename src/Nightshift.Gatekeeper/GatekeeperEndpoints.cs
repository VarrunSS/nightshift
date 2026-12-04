using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.Extensions.Options;

namespace Nightshift.Gatekeeper;

/// <summary>The metadata part of the multipart request, as the Dispatcher sends it.</summary>
public sealed record PublishMetadata(
    string? ShiftId,
    string? Repo,
    string? BaseRef,
    string? BaseSha,
    int IssueNumber,
    int Attempt);

/// <summary>The JSON the Gatekeeper answers with.</summary>
public sealed record PublishResponse(
    string Verdict,
    IReadOnlyList<string> Reasons,
    [property: JsonPropertyName("head_sha")] string? HeadSha,
    [property: JsonPropertyName("pr_url")] string? PrUrl);

public static partial class GatekeeperEndpoints
{
    internal static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web)
    {
        PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower,
        DefaultIgnoreCondition = JsonIgnoreCondition.Never,
    };

    public static void MapGatekeeper(this IEndpointRouteBuilder app)
    {
        app.MapGet("/livez", () => Results.Ok());
        app.MapPost("/v1/publish", PublishAsync);
        app.MapGet("/v1/verdict/{shiftId}/{attempt:int}", GetVerdictAsync);
    }

    // The Dispatcher's reaper asks this for a shift whose lease expired while it was being gated, so
    // it settles the shift from what the Gatekeeper decided instead of running it again. "none" means
    // nothing is stored for that attempt.
    private static async Task<IResult> GetVerdictAsync(
        string shiftId,
        int attempt,
        HttpContext http,
        IOptions<GatekeeperOptions> options,
        IVerdictStore store)
    {
        if (!IsAuthorized(http.Request.Headers.Authorization.ToString(), options.Value.GateKey))
        {
            return Results.StatusCode(StatusCodes.Status401Unauthorized);
        }

        if (!Core.ShiftId.IsValid(shiftId) || attempt < 1)
        {
            return Results.BadRequest(new { error = "a valid shift id and an attempt of at least 1 are required" });
        }

        var outcome = await store.GetAsync(shiftId, attempt, http.RequestAborted);
        return outcome is null
            ? Results.Json(new PublishResponse("none", [], null, null), Json)
            : Results.Json(new PublishResponse(outcome.Verdict, outcome.Reasons, outcome.HeadSha, outcome.PrUrl), Json);
    }

    private static async Task<IResult> PublishAsync(
        HttpContext http,
        IOptions<GatekeeperOptions> options,
        GatekeeperService service,
        ILogger<GatekeeperService> log)
    {
        var settings = options.Value;
        if (!IsAuthorized(http.Request.Headers.Authorization.ToString(), settings.GateKey))
        {
            return Results.StatusCode(StatusCodes.Status401Unauthorized);
        }

        if (!http.Request.HasFormContentType)
        {
            return Results.BadRequest(new { error = "expected multipart/form-data" });
        }

        IFormCollection form;
        try
        {
            form = await http.Request.ReadFormAsync(http.RequestAborted);
        }
        catch (Exception e) when (e is InvalidDataException or BadHttpRequestException or IOException)
        {
            return Results.StatusCode(StatusCodes.Status413PayloadTooLarge);
        }

        var bundle = form.Files.GetFile("bundle");
        var result = form.Files.GetFile("result");
        if (bundle is null || result is null || !form.TryGetValue("metadata", out var metadataText))
        {
            return Results.BadRequest(new { error = "the metadata, bundle and result parts are all required" });
        }

        if (bundle.Length > settings.MaxBundleBytes || result.Length > settings.MaxResultBytes)
        {
            return Results.StatusCode(StatusCodes.Status413PayloadTooLarge);
        }

        var metadataJson = metadataText.ToString();
        if (Encoding.UTF8.GetByteCount(metadataJson) > GatekeeperOptions.DefaultMaxMetadataBytes)
        {
            return Results.StatusCode(StatusCodes.Status413PayloadTooLarge);
        }

        PublishMetadata? metadata;
        try
        {
            metadata = JsonSerializer.Deserialize<PublishMetadata>(metadataJson, Json);
        }
        catch (JsonException)
        {
            metadata = null;
        }

        if (metadata is null)
        {
            return Results.BadRequest(new { error = "the metadata part is not valid JSON" });
        }

        var request = new PublishRequest(
            metadata.ShiftId ?? string.Empty,
            metadata.Repo ?? string.Empty,
            metadata.BaseRef ?? string.Empty,
            metadata.BaseSha ?? string.Empty,
            metadata.IssueNumber,
            metadata.Attempt,
            await ReadAllAsync(bundle, http.RequestAborted),
            await ReadAllAsync(result, http.RequestAborted));

        var shown = Loggable(request.ShiftId);
        try
        {
            var outcome = await service.HandleAsync(request, http.RequestAborted);
            LogOutcome(log, shown, request.Attempt, outcome.Verdict);
            return Results.Json(new PublishResponse(outcome.Verdict, outcome.Reasons, outcome.HeadSha, outcome.PrUrl), Json);
        }
        catch (GatekeeperUnavailableException e)
        {
            LogUndecided(log, shown, request.Attempt, e.Message);
            return Results.StatusCode(StatusCodes.Status503ServiceUnavailable);
        }
    }

    [LoggerMessage(Level = LogLevel.Information, Message = "Shift {ShiftId} attempt {Attempt}: {Verdict}")]
    private static partial void LogOutcome(ILogger logger, string shiftId, int attempt, string verdict);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Shift {ShiftId} attempt {Attempt}: not decided: {Reason}")]
    private static partial void LogUndecided(ILogger logger, string shiftId, int attempt, string reason);

    private static string Loggable(string text) =>
        new(text.Where(c => c is >= ' ' and not '\u007f').Take(80).ToArray());

    private static async Task<byte[]> ReadAllAsync(IFormFile file, CancellationToken cancellationToken)
    {
        await using var stream = file.OpenReadStream();
        using var buffer = new MemoryStream(checked((int)file.Length));
        await stream.CopyToAsync(buffer, cancellationToken);
        return buffer.ToArray();
    }

    /// <summary>True when the header is <c>Bearer &lt;key&gt;</c> with the configured key. Compared in constant time.</summary>
    internal static bool IsAuthorized(string header, string? key)
    {
        if (string.IsNullOrEmpty(key) || !header.StartsWith("Bearer ", StringComparison.Ordinal))
        {
            return false;
        }

        // Hash both sides so the comparison does not depend on the length of the guess.
        var given = SHA256.HashData(Encoding.UTF8.GetBytes(header["Bearer ".Length..]));
        var expected = SHA256.HashData(Encoding.UTF8.GetBytes(key));
        return CryptographicOperations.FixedTimeEquals(given, expected);
    }
}
