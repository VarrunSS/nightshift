using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using Nightshift.Core.Credentials;

namespace Nightshift.Dispatcher.Gate;

/// <summary>
/// Talks to the Gatekeeper over HTTP. Contract (matches <c>Nightshift.Gatekeeper</c>):
/// <c>POST {base}/v1/publish</c>, multipart/form-data with a field <c>metadata</c> (JSON: shift_id, repo,
/// base_ref, base_sha, issue_number, attempt) and files <c>bundle</c> and <c>result</c>, header
/// <c>Authorization: Bearer &lt;gate key&gt;</c>; answer JSON <c>{verdict, reasons[], head_sha, pr_url}</c>.
/// <c>GET {base}/v1/verdict/{shift_id}/{attempt}</c> (the Gatekeeper must add it: 200 <c>{"verdict":"none"}</c> when it has none; a 404 means the endpoint is missing and is an error, never "no verdict").
/// </summary>
public sealed class HttpGatekeeperClient : IGatekeeperClient
{
    internal static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web)
    {
        PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower,
        DefaultIgnoreCondition = JsonIgnoreCondition.Never,
    };

    private readonly HttpClient _http;
    private readonly Uri _baseUri;
    private readonly ICredentialResolver _resolver;
    private readonly string _keyReference;

    public HttpGatekeeperClient(HttpClient http, Uri baseUri, ICredentialResolver resolver, string gateKeyReference)
    {
        ArgumentNullException.ThrowIfNull(http);
        ArgumentNullException.ThrowIfNull(baseUri);
        ArgumentNullException.ThrowIfNull(resolver);
        ArgumentException.ThrowIfNullOrEmpty(gateKeyReference);
        _http = http;
        _baseUri = baseUri;
        _resolver = resolver;
        _keyReference = gateKeyReference;
    }

    public async Task<GateVerdict> PublishAsync(
        PublishMetadata metadata,
        ReadOnlyMemory<byte> bundle,
        ReadOnlyMemory<byte> result,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(metadata);
        using var form = new MultipartFormDataContent();
        form.Add(new StringContent(JsonSerializer.Serialize(metadata, Json), Encoding.UTF8, "application/json"), "metadata");
        form.Add(new ReadOnlyMemoryContent(bundle), "bundle", "shift.bundle");
        form.Add(new ReadOnlyMemoryContent(result), "result", "result.json");
        using var request = new HttpRequestMessage(HttpMethod.Post, new Uri(_baseUri, "v1/publish")) { Content = form };
        request.Headers.Authorization = Authorization();

        using var response = await SendAsync(request, cancellationToken);
        if (!response.IsSuccessStatusCode)
        {
            var status = (int)response.StatusCode;
            throw new GatekeeperException($"the Gatekeeper answered HTTP {status}", retriable: status >= 500 || status == 429);
        }

        return await ReadVerdictAsync(response, cancellationToken) ?? throw new GatekeeperException("the Gatekeeper's answer had no verdict", retriable: false);
    }

    public async Task<GateVerdict?> GetVerdictAsync(string shiftId, int attempt, CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrEmpty(shiftId);
        var path = $"v1/verdict/{Uri.EscapeDataString(shiftId)}/{attempt}";
        using var request = new HttpRequestMessage(HttpMethod.Get, new Uri(_baseUri, path));
        request.Headers.Authorization = Authorization();

        using var response = await SendAsync(request, cancellationToken);
        if (!response.IsSuccessStatusCode)
        {
            var status = (int)response.StatusCode;
            throw new GatekeeperException($"the Gatekeeper answered HTTP {status}", retriable: status >= 500 || status == 429);
        }

        return await ReadVerdictAsync(response, cancellationToken, allowNone: true);
    }

    private AuthenticationHeaderValue Authorization()
    {
        try
        {
            return new AuthenticationHeaderValue("Bearer", _resolver.Resolve(_keyReference));
        }
        catch (CredentialException e)
        {
            throw new GatekeeperException(e.Message, retriable: false, e);
        }
    }

    private async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        try
        {
            return await _http.SendAsync(request, cancellationToken);
        }
        catch (HttpRequestException e)
        {
            throw new GatekeeperException($"the Gatekeeper could not be reached: {e.GetType().Name}", retriable: true, e);
        }
    }

    private static async Task<GateVerdict?> ReadVerdictAsync(HttpResponseMessage response, CancellationToken cancellationToken, bool allowNone = false)
    {
        VerdictBody? body;
        try
        {
            body = await response.Content.ReadFromJsonAsync<VerdictBody>(Json, cancellationToken);
        }
        catch (JsonException e)
        {
            throw new GatekeeperException("the Gatekeeper's answer was not valid JSON", retriable: false, e);
        }

        if (allowNone && body?.Verdict == "none")
        {
            return null;
        }

        var kind = body?.Verdict switch
        {
            "accepted" => GateVerdictKind.Accepted,
            "refused" => GateVerdictKind.Refused,
            _ => (GateVerdictKind?)null,
        };
        if (body is null || kind is null)
        {
            throw new GatekeeperException("the Gatekeeper's answer had no known verdict", retriable: false);
        }

        if (kind == GateVerdictKind.Accepted && string.IsNullOrEmpty(body.PrUrl))
        {
            throw new GatekeeperException("the Gatekeeper accepted the shift but gave no pull request URL", retriable: false);
        }

        return new GateVerdict(kind.Value, body.Reasons ?? [], body.HeadSha, body.PrUrl);
    }

    private sealed record VerdictBody(
        string? Verdict,
        IReadOnlyList<string>? Reasons,
        [property: JsonPropertyName("head_sha")] string? HeadSha,
        [property: JsonPropertyName("pr_url")] string? PrUrl);
}
