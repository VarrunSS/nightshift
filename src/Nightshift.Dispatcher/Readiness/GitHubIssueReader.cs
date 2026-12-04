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
public sealed class GitHubIssueReader : IIssueReader, IReadyIssueLister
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

        var text = await PostAsync(Query, new { owner = repo[..slash], name = repo[(slash + 1)..], number }, "the issue read", cancellationToken);
        return Parse(text);
    }

    internal const string ListQuery =
        """
        query($owner: String!, $name: String!, $label: String!, $after: String) {
          repository(owner: $owner, name: $name) {
            issues(states: OPEN, labels: [$label], first: 50, after: $after, orderBy: {field: CREATED_AT, direction: ASC}) {
              pageInfo { hasNextPage endCursor }
              nodes {
                number
                timelineItems(itemTypes: [LABELED_EVENT], last: 20) {
                  nodes { ... on LabeledEvent { id createdAt label { name } } }
                }
              }
            }
          }
        }
        """;

    /// <summary>The most pages (of 50) one listing reads, so a repo with a huge backlog cannot make a tick unbounded.</summary>
    public const int MaxListPages = 4;

    public async Task<IReadOnlyList<ReadyIssue>> ListReadyAsync(string repo, string label, CancellationToken cancellationToken)
    {
        var slash = repo.IndexOf('/', StringComparison.Ordinal);
        if (slash <= 0 || slash == repo.Length - 1)
        {
            throw new IssueReadException("the repo must look like owner/name");
        }

        var issues = new List<ReadyIssue>();
        string? after = null;
        for (var page = 0; page < MaxListPages; page++)
        {
            var text = await PostAsync(
                ListQuery,
                new { owner = repo[..slash], name = repo[(slash + 1)..], label, after },
                "the issue listing",
                cancellationToken);
            var (found, next) = ParseList(text, label);
            issues.AddRange(found);
            if (next is null)
            {
                break;
            }

            after = next;
        }

        return issues;
    }

    /// <summary>Turns a listing response into issues and the cursor of the next page (null on the last). Public for canned-response tests.</summary>
    public static (IReadOnlyList<ReadyIssue> Issues, string? NextCursor) ParseList(string json, string label)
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
                || !repository.TryGetProperty("issues", out var issues)
                || issues.ValueKind != JsonValueKind.Object)
            {
                throw new IssueReadException("the repo was not found (or the token cannot see it)");
            }

            var result = new List<ReadyIssue>();
            if (issues.TryGetProperty("nodes", out var nodes) && nodes.ValueKind == JsonValueKind.Array)
            {
                foreach (var node in nodes.EnumerateArray())
                {
                    if (node.ValueKind != JsonValueKind.Object
                        || !node.TryGetProperty("number", out var number)
                        || number.ValueKind != JsonValueKind.Number
                        || !number.TryGetInt32(out var n)
                        || n < 1)
                    {
                        continue;
                    }

                    DateTimeOffset? at = null;
                    string? eventId = null;
                    if (node.TryGetProperty("timelineItems", out var timeline) && timeline.TryGetProperty("nodes", out var events) && events.ValueKind == JsonValueKind.Array)
                    {
                        foreach (var item in events.EnumerateArray())
                        {
                            if (item.ValueKind == JsonValueKind.Object
                                && item.TryGetProperty("label", out var l)
                                && l.ValueKind == JsonValueKind.Object
                                && string.Equals(Text(l, "name"), label, StringComparison.OrdinalIgnoreCase)
                                && Time(item, "createdAt") is { } created
                                && (at is null || created > at))
                            {
                                at = created;
                                eventId = Text(item, "id");
                            }
                        }
                    }

                    // The `issues` field never returns pull requests; the flag is for listers that can.
                    result.Add(new ReadyIssue(n, false, eventId));
                }
            }

            string? next = null;
            if (issues.TryGetProperty("pageInfo", out var pageInfo)
                && pageInfo.ValueKind == JsonValueKind.Object
                && pageInfo.TryGetProperty("hasNextPage", out var more)
                && more.ValueKind == JsonValueKind.True)
            {
                next = Text(pageInfo, "endCursor");
            }

            return (result, next);
        }
    }

    private async Task<string> PostAsync(string query, object variables, string what, CancellationToken cancellationToken)
    {
        string token;
        try
        {
            token = _resolver.Resolve(_tokenReference);
        }
        catch (CredentialException e)
        {
            throw new IssueReadException(e.Message, e);
        }

        var body = JsonSerializer.Serialize(new { query, variables });
        using var request = new HttpRequestMessage(HttpMethod.Post, _endpoint)
        {
            Content = new StringContent(body, Encoding.UTF8, "application/json"),
        };
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        request.Headers.UserAgent.ParseAdd("nightshift-dispatcher");

        try
        {
            using var response = await _http.SendAsync(request, cancellationToken);
            if (!response.IsSuccessStatusCode)
            {
                throw new IssueReadException($"GitHub answered HTTP {(int)response.StatusCode} for {what}");
            }

            return await response.Content.ReadAsStringAsync(cancellationToken);
        }
        catch (HttpRequestException e)
        {
            throw new IssueReadException($"GitHub could not be reached: {e.GetType().Name}", e);
        }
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
