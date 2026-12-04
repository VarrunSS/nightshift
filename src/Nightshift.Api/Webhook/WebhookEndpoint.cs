using System.Net.Mime;
using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.Net.Http.Headers;
using Nightshift.Queue;
using Nightshift.Queue.Intake;

namespace Nightshift.Api.Webhook;

/// <summary>
/// <c>POST /webhook/github</c>: the only route on the webhook listener. Checks in this order, cheapest first, and parses
/// nothing before the signature is verified: content type, size, signature over the raw bytes, delivery id (a repeat is
/// answered and dropped), event type. Only an <c>issues</c> event with action <c>labeled</c> and the ready label queues
/// anything, and then only the repo, the issue number and the delivery id: the payload's title, body and every other field
/// are never read, stored or echoed (the Dispatcher re-reads the issue at claim time, ADR 0003).
/// </summary>
public static partial class WebhookEndpoint
{
    public const string Path = "/webhook/github";
    public const string ReadyLabel = "nightshift:ready";
    public const string LabelEventPrefix = "webhook:";

    public static async Task HandleAsync(HttpContext http)
    {
        var request = http.Request;
        if (!string.Equals(request.Path.Value, Path, StringComparison.Ordinal) || !HttpMethods.IsPost(request.Method))
        {
            http.Response.StatusCode = StatusCodes.Status404NotFound;
            return;
        }

        var services = http.RequestServices;
        var options = services.GetRequiredService<ApiOptions>();
        var secrets = services.GetRequiredService<ApiSecrets>();
        var log = services.GetRequiredService<ILoggerFactory>().CreateLogger("Nightshift.Api.Webhook");
        if (secrets.WebhookSecret is not { } secret)
        {
            // Only possible in Development; outside it the Api does not start without the secret.
            await Reply(http, StatusCodes.Status503ServiceUnavailable, "error", "webhook_secret_not_configured");
            return;
        }

        if (!IsJson(request.ContentType))
        {
            await Reply(http, StatusCodes.Status415UnsupportedMediaType, "rejected", "content_type_must_be_application_json");
            return;
        }

        if (request.ContentLength > options.MaxWebhookBodyBytes)
        {
            await Reply(http, StatusCodes.Status413PayloadTooLarge, "rejected", "body_too_large");
            return;
        }

        var signature = request.Headers["X-Hub-Signature-256"].ToString();
        if (signature.Length == 0)
        {
            await Reply(http, StatusCodes.Status401Unauthorized, "unauthorized", "signature");
            return;
        }

        byte[]? body;
        try
        {
            body = await ReadBodyAsync(request, options.MaxWebhookBodyBytes, http.RequestAborted);
        }
        catch (BadHttpRequestException)
        {
            body = null;
        }

        if (body is null)
        {
            await Reply(http, StatusCodes.Status413PayloadTooLarge, "rejected", "body_too_large");
            return;
        }

        // Verified before anything is parsed. A wrong secret, a different body and a malformed header look the same.
        if (!WebhookSignature.IsValid(signature, secret, body))
        {
            await Reply(http, StatusCodes.Status401Unauthorized, "unauthorized", "signature");
            return;
        }

        var delivery = request.Headers["X-GitHub-Delivery"].ToString();
        var eventName = request.Headers["X-GitHub-Event"].ToString();
        if (!DeliveryId().IsMatch(delivery) || !EventName().IsMatch(eventName))
        {
            await Reply(http, StatusCodes.Status400BadRequest, "rejected", "missing_or_malformed_delivery_headers");
            return;
        }

        var deliveries = services.GetRequiredService<IWebhookDeliveries>();
        var recorded = false;
        try
        {
            if (!await deliveries.TryBeginAsync(delivery, http.RequestAborted))
            {
                await Reply(http, StatusCodes.Status200OK, "duplicate", "delivery_already_seen");
                return;
            }

            recorded = true;
            await ProcessAsync(http, services.GetRequiredService<IntakeService>(), log, eventName, delivery, body);
        }
        catch (Exception e) when (e is not OperationCanceledException)
        {
            // The database (or the queue) failed. Forget the delivery so GitHub's redelivery is processed, and say nothing more.
            LogUnavailable(log, e.GetType().Name);
            if (recorded)
            {
                try
                {
                    await deliveries.ForgetAsync(delivery, CancellationToken.None);
                }
                catch (Exception forget) when (forget is not OperationCanceledException)
                {
                    LogUnavailable(log, forget.GetType().Name);
                }
            }

            if (!http.Response.HasStarted)
            {
                await Reply(http, StatusCodes.Status503ServiceUnavailable, "error", "unavailable");
            }
        }
    }

    private static async Task ProcessAsync(HttpContext http, IntakeService intake, ILogger log, string eventName, string delivery, byte[] body)
    {
        if (eventName == "ping")
        {
            await Reply(http, StatusCodes.Status200OK, "pong", null);
            return;
        }

        if (eventName != "issues")
        {
            await Reply(http, StatusCodes.Status202Accepted, "ignored", "event_not_handled");
            return;
        }

        JsonDocument document;
        try
        {
            document = JsonDocument.Parse(body, new JsonDocumentOptions { MaxDepth = 32 });
        }
        catch (JsonException)
        {
            await Reply(http, StatusCodes.Status400BadRequest, "rejected", "malformed_json");
            return;
        }

        using (document)
        {
            // The three things we take: the repo's full name, the issue's number and whether it is a pull request.
            // Nothing else in the payload is read, least of all its text.
            var root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object || Text(root, "action") != "labeled")
            {
                await Reply(http, StatusCodes.Status202Accepted, "ignored", "action_not_handled");
                return;
            }

            if (!root.TryGetProperty("label", out var label) || !string.Equals(Text(label, "name"), ReadyLabel, StringComparison.OrdinalIgnoreCase))
            {
                await Reply(http, StatusCodes.Status202Accepted, "ignored", "not_the_ready_label");
                return;
            }

            if (!root.TryGetProperty("issue", out var issue) || issue.ValueKind != JsonValueKind.Object
                || !issue.TryGetProperty("number", out var number) || number.ValueKind != JsonValueKind.Number || !number.TryGetInt32(out var n)
                || !root.TryGetProperty("repository", out var repository) || Text(repository, "full_name") is not { } repo
                || !IntakeService.IsRepoName(repo))
            {
                await Reply(http, StatusCodes.Status202Accepted, "refused", "malformed");
                return;
            }

            if (issue.TryGetProperty("pull_request", out var pull) && pull.ValueKind != JsonValueKind.Null)
            {
                await Reply(http, StatusCodes.Status202Accepted, "refused", "pull_request");
                return;
            }

            var result = await intake.SubmitAsync(new IntakeRequest(repo, n, "webhook", LabelEventPrefix + delivery), http.RequestAborted);
            switch (result)
            {
                case IntakeQueued queued:
                    LogQueued(log, queued.Repo, n, queued.Id);
                    await Reply(http, StatusCodes.Status202Accepted, "queued", null, queued.Id);
                    break;
                case IntakeAlreadyQueued:
                    await Reply(http, StatusCodes.Status200OK, "already_queued", null);
                    break;
                case IntakeRefused refused:
                    // The repo name was validated above, so it is safe to log; the payload's text never is.
                    LogRefused(log, repo, n, refused.Kind.ToString());
                    await Reply(http, StatusCodes.Status202Accepted, "refused", refused.Kind == IntakeRefusal.RepoNotAllowed ? "repo_not_allowed" : "refused");
                    break;
                default:
                    break;
            }
        }
    }

    private static string? Text(JsonElement element, string name) =>
        element.ValueKind == JsonValueKind.Object && element.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String
            ? value.GetString()
            : null;

    private static bool IsJson(string? contentType) =>
        MediaTypeHeaderValue.TryParse(contentType, out var parsed)
        && string.Equals(parsed.MediaType.Value, MediaTypeNames.Application.Json, StringComparison.OrdinalIgnoreCase);

    /// <summary>The whole body, or null when it is longer than <paramref name="limit"/>. Reads at most limit + 1 bytes.</summary>
    private static async Task<byte[]?> ReadBodyAsync(HttpRequest request, int limit, CancellationToken cancellationToken)
    {
        using var buffer = new MemoryStream();
        var chunk = new byte[16 * 1024];
        int read;
        while ((read = await request.Body.ReadAsync(chunk, cancellationToken)) > 0)
        {
            if (buffer.Length + read > limit)
            {
                return null;
            }

            buffer.Write(chunk, 0, read);
        }

        return buffer.ToArray();
    }

    // The response is a status word and a fixed reason code: never anything from the payload or the signature.
    private static Task Reply(HttpContext http, int status, string word, string? reason, Guid? shiftId = null)
    {
        http.Response.StatusCode = status;
        http.Response.ContentType = "application/json";
        object body = (reason, shiftId) switch
        {
            (null, null) => new { status = word },
            (null, { } id) => new { status = word, shift_id = id.ToString("D") },
            (_, _) => new { status = word, reason },
        };
        return http.Response.WriteAsync(JsonSerializer.Serialize(body), http.RequestAborted);
    }

    [GeneratedRegex(@"^[0-9a-fA-F-]{36}\z", RegexOptions.CultureInvariant)]
    private static partial Regex DeliveryId();

    [GeneratedRegex(@"^[a-z_]{1,50}\z", RegexOptions.CultureInvariant)]
    private static partial Regex EventName();

    [LoggerMessage(Level = LogLevel.Information, Message = "Webhook: queued {Repo}#{Issue} as shift {ShiftId}")]
    private static partial void LogQueued(ILogger logger, string repo, int issue, Guid shiftId);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Webhook: refused {Repo}#{Issue}: {Kind}")]
    private static partial void LogRefused(ILogger logger, string repo, int issue, string kind);

    [LoggerMessage(Level = LogLevel.Error, Message = "Webhook: the queue could not be used ({Error}); answering 503 so GitHub redelivers")]
    private static partial void LogUnavailable(ILogger logger, string error);
}
