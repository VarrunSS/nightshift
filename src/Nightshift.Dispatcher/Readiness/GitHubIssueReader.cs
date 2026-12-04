using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using Nightshift.Core.Credentials;

namespace Nightshift.Dispatcher.Readiness;

/// <summary>
/// Reads an issue through GitHub's GraphQL API with the read token.
/// NOT VERIFIED AGAINST LIVE GITHUB: the query and the parser follow GitHub's documented schema and are
/// tested only against canned responses. The first run against a real repo is the check.
/// </summary>
public sealed class GitHubIssueReader : IIssueReader
{
    public const string Endpoint = "https://api.github.com/graphql";
    public const string ReadyLabel = ReadinessCheck.DefaultLabel;

    internal const string Query =
        """
        query($owner: String!, $name: String!, $number: Int!) {
          repository(owner: $owner, name: $name) {
            issueOrPullRequest(number: $number) {
              __typename
              ... on Issue {
                state
                title
                body
                lastEditedAt
                author { login }
                labels(first: 50) { nodes { name } }
                timelineItems(itemTypes: [LABELED_EVENT], last: 20) {
                  nodes { ... on LabeledEvent { id createdAt label { name } } }
                }
              }
            }
          }
        }
        """;

    private readonly HttpClient _http;
    private readonly ICredentialResolver _resolver;
    private readonly string _tokenReference;
    private readonly Uri _endpoint;

    public GitHubIssueReader(HttpClient http, ICredentialResolver resolver, string tokenReference, Uri? endpoint = null)
    {
        ArgumentNullException.ThrowIfNull(http);
        ArgumentNullException.ThrowIfNull(resolver);
        ArgumentException.ThrowIfNullOrEmpty(tokenReference);
        _http = http;
        _resolver = resolver;
        _tokenReference = tokenReference;
        _endpoint = endpoint ?? new Uri(Endpoint);
    }

    public async Task<IssueSnapshot> ReadAsync(string repo, int number, CancellationToken cancellationToken)
    {
        var slash = repo.IndexOf('/', StringComparison.Ordinal);
        if (slash <= 0 || slash == repo.Length - 1)
        {
            throw new IssueReadException("the repo must look like owner/name");
        }

        string token;
        try
        {
            token = _resolver.Resolve(_tokenReference);
        }
        catch (CredentialException e)
        {
            throw new IssueReadException(e.Message, e);
        }

        var body = JsonSerializer.Serialize(new
        {
            query = Query,
            variables = new { owner = repo[..slash], name = repo[(slash + 1)..], number },
        });
        using var request = new HttpRequestMessage(HttpMethod.Post, _endpoint)
        {
            Content = new StringContent(body, Encoding.UTF8, "application/json"),
        };
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        request.Headers.UserAgent.ParseAdd("nightshift-dispatcher");

        string text;
        try
        {
            using var response = await _http.SendAsync(request, cancellationToken);
            if (!response.IsSuccessStatusCode)
            {
                throw new IssueReadException($"GitHub answered HTTP {(int)response.StatusCode} for the issue read");
            }

            text = await response.Content.ReadAsStringAsync(cancellationToken);
        }
        catch (HttpRequestException e)
        {
            throw new IssueReadException($"GitHub could not be reached: {e.GetType().Name}", e);
        }

        return Parse(text);
    }

    /// <summary>Turns the GraphQL response body into a snapshot. Public so it can be tested on canned responses.</summary>
    public static IssueSnapshot Parse(string json)
    {
        JsonDocument document;
        try
        {
            document = JsonDocument.Parse(json);
        }
        catch (JsonException e)
        {
            throw new IssueReadException("GitHub's answer was not JSON", e);
        }

        using (document)
        {
            var root = document.RootElement;
            if (root.TryGetProperty("errors", out var errors) && errors.ValueKind == JsonValueKind.Array && errors.GetArrayLength() > 0)
            {
                var first = errors[0].TryGetProperty("message", out var m) ? m.GetString() : "unknown error";
                throw new IssueReadException($"GitHub reported an error: {first}");
            }

            if (!root.TryGetProperty("data", out var data)
                || data.ValueKind != JsonValueKind.Object
                || !data.TryGetProperty("repository", out var repository)
                || repository.ValueKind != JsonValueKind.Object
                || !repository.TryGetProperty("issueOrPullRequest", out var node)
                || node.ValueKind != JsonValueKind.Object)
            {
                throw new IssueReadException("the issue was not found (or the token cannot see it)");
            }

            if (Text(node, "__typename") == "PullRequest")
            {
                return new IssueSnapshot("OPEN", true, [], string.Empty, string.Empty, null, null, null, null);
            }

            var labels = new List<string>();
            if (node.TryGetProperty("labels", out var labelBox) && labelBox.TryGetProperty("nodes", out var labelNodes) && labelNodes.ValueKind == JsonValueKind.Array)
            {
                labels.AddRange(labelNodes.EnumerateArray().Select(l => Text(l, "name")).OfType<string>());
            }

            DateTimeOffset? readyAt = null;
            string? readyId = null;
            if (node.TryGetProperty("timelineItems", out var timeline) && timeline.TryGetProperty("nodes", out var events) && events.ValueKind == JsonValueKind.Array)
            {
                foreach (var item in events.EnumerateArray())
                {
                    if (item.ValueKind != JsonValueKind.Object
                        || !item.TryGetProperty("label", out var label)
                        || label.ValueKind != JsonValueKind.Object
                        || !string.Equals(Text(label, "name"), ReadyLabel, StringComparison.OrdinalIgnoreCase)
                        || Time(item, "createdAt") is not { } at)
                    {
                        continue;
                    }

                    if (readyAt is null || at > readyAt)
                    {
                        readyAt = at;
                        readyId = Text(item, "id");
                    }
                }
            }

            string? author = null;
            if (node.TryGetProperty("author", out var a) && a.ValueKind == JsonValueKind.Object)
            {
                author = Text(a, "login");
            }

            return new IssueSnapshot(
                Text(node, "state") ?? string.Empty,
                false,
                labels,
                Text(node, "title") ?? string.Empty,
                Text(node, "body") ?? string.Empty,
                author,
                Time(node, "lastEditedAt"),
                readyAt,
                readyId);
        }
    }

    private static string? Text(JsonElement element, string name) =>
        element.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() : null;

    private static DateTimeOffset? Time(JsonElement element, string name) =>
        Text(element, name) is { } text && DateTimeOffset.TryParse(text, System.Globalization.CultureInfo.InvariantCulture, System.Globalization.DateTimeStyles.AssumeUniversal, out var value)
            ? value
            : null;
}
