using System.Text.Json;
using System.Text.Json.Serialization;
using Nightshift.Core.Config;
using Nightshift.Queue;
using Nightshift.Queue.Artifacts;
using Nightshift.Queue.Intake;

namespace Nightshift.Api.Dashboard;

/// <summary>
/// The dashboard's REST API, all under <c>/api/v1/</c> on the dashboard listener and so all behind the
/// <see cref="DashboardGuard"/>. JSON only. The shift text the dashboard shows (a reason, the agent's summary, the transcript,
/// event data) is untrusted and is returned as plain strings; nothing here renders it. Errors are <c>{"error": "..."}</c> with
/// fixed text, never an echo of the request.
/// </summary>
public static class DashboardEndpoints
{
    public const string Prefix = "/api/v1";
    public const int DefaultShiftLimit = 50;
    public const int DefaultTranscriptLimit = 200;
    public const int MaxTranscriptLimit = 1000;
    public const int MaxEvents = 500;
    public const string DashboardSource = "dashboard";

    private static readonly JsonSerializerOptions BodyOptions = new(JsonSerializerDefaults.Web)
    {
        UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow,
        AllowTrailingCommas = false,
        NumberHandling = JsonNumberHandling.Strict,
    };

    public static void Map(IEndpointRouteBuilder routes)
    {
        ArgumentNullException.ThrowIfNull(routes);
        var api = routes.MapGroup(Prefix);
        api.MapGet("/whoami", () => Results.Json(new { ok = true }));
        api.MapGet("/shifts", ListShifts);
        api.MapGet("/shifts/{id}", GetShift);
        api.MapGet("/shifts/{id}/transcript", GetTranscript);
        api.MapPost("/shifts", Enqueue);
        api.MapPost("/shifts/{id}/cancel", Cancel);
        api.MapGet("/workbenches", Workbenches);
        api.MapGet("/health", Health);
        api.MapGet("/stream", StreamEndpoint.HandleAsync);
    }

    private static IResult Error(int status, string message) => Results.Json(new ErrorBody(message), statusCode: status);

    // ---- shifts ----

    private static async Task<IResult> ListShifts(HttpContext http, ShiftQueue queue, CancellationToken ct)
    {
        var query = http.Request.Query;
        string? state = null;
        if (query.TryGetValue("state", out var stateValues) && stateValues.ToString() is { Length: > 0 } stateText)
        {
            if (!ShiftFilter.IsKnownState(stateText))
            {
                return Error(StatusCodes.Status400BadRequest, "state is not one of queued, running, gating, publishing, succeeded, failed, skipped, cancelled or active");
            }

            state = stateText;
        }

        string? repo = null;
        if (query.TryGetValue("repo", out var repoValues) && repoValues.ToString() is { Length: > 0 } repoText)
        {
            if (!IntakeService.IsRepoName(repoText))
            {
                return Error(StatusCodes.Status400BadRequest, "repo must look like owner/name");
            }

            repo = repoText;
        }

        Guid? before = null;
        if (query.TryGetValue("before", out var beforeValues) && beforeValues.ToString() is { Length: > 0 } beforeText)
        {
            if (!Guid.TryParse(beforeText, out var cursor))
            {
                return Error(StatusCodes.Status400BadRequest, "before must be a shift id");
            }

            before = cursor;
        }

        var limit = DefaultShiftLimit;
        if (query.TryGetValue("limit", out var limitValues) && limitValues.ToString() is { Length: > 0 } limitText
            && (!int.TryParse(limitText, System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out limit) || limit < 1 || limit > ShiftFilter.MaxLimit))
        {
            return Error(StatusCodes.Status400BadRequest, $"limit must be a number from 1 to {ShiftFilter.MaxLimit}");
        }

        var page = await queue.ListShiftsAsync(new ShiftFilter(state, repo, before, limit), ct);
        return page is null
            ? Error(StatusCodes.Status400BadRequest, "before does not name a shift")
            : Results.Json(new ShiftPageBody([.. page.Items.Select(ShiftBody.From)], page.Next));
    }

    private static async Task<IResult> GetShift(string id, ShiftQueue queue, CancellationToken ct)
    {
        if (!Guid.TryParse(id, out var shiftId) || await queue.GetAsync(shiftId, ct) is not { } shift)
        {
            return Error(StatusCodes.Status404NotFound, "no such shift");
        }

        var events = await queue.ListEventsAsync(shiftId, ct);
        var artifacts = await queue.GetArtifactsAsync(shiftId, ct);
        var shown = events.Count > MaxEvents ? events.Skip(events.Count - MaxEvents) : events;
        return Results.Json(new ShiftDetailBody(
            ShiftBody.From(shift),
            [.. shown.Select(EventBody.From)],
            events.Count > MaxEvents,
            artifacts is null ? null : ArtifactsBody.From(artifacts)));
    }

    private static async Task<IResult> GetTranscript(string id, HttpContext http, ShiftQueue queue, CancellationToken ct)
    {
        if (!Guid.TryParse(id, out var shiftId))
        {
            return Error(StatusCodes.Status404NotFound, "no such shift");
        }

        var from = 0;
        if (http.Request.Query.TryGetValue("from", out var fromValues) && fromValues.ToString() is { Length: > 0 } fromText
            && (!int.TryParse(fromText, System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out from)))
        {
            return Error(StatusCodes.Status400BadRequest, "from must be a line number");
        }

        var limit = DefaultTranscriptLimit;
        if (http.Request.Query.TryGetValue("limit", out var limitValues) && limitValues.ToString() is { Length: > 0 } limitText
            && (!int.TryParse(limitText, System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out limit) || limit < 1 || limit > MaxTranscriptLimit))
        {
            return Error(StatusCodes.Status400BadRequest, $"limit must be a number from 1 to {MaxTranscriptLimit}");
        }

        var page = await queue.GetTranscriptPageAsync(shiftId, from, limit, ct);
        return page is null
            ? Error(StatusCodes.Status404NotFound, "no transcript for this shift")
            : Results.Json(new TranscriptBody(page.From, page.Lines, page.Total, page.Next, page.Truncated, page.Bytes));
    }

    private static async Task<IResult> Enqueue(HttpContext http, IntakeService intake, CancellationToken ct)
    {
        EnqueueBody? body;
        try
        {
            body = await http.Request.ReadFromJsonAsync<EnqueueBody>(BodyOptions, ct);
        }
        catch (JsonException)
        {
            return Error(StatusCodes.Status400BadRequest, "the body must be JSON like {\"repo\": \"owner/name\", \"issue\": 7}");
        }

        if (body?.Repo is not { } repo || body.Issue is not { } issue)
        {
            return Error(StatusCodes.Status400BadRequest, "the body must be JSON like {\"repo\": \"owner/name\", \"issue\": 7}");
        }

        var result = await intake.SubmitAsync(new IntakeRequest(repo, issue, DashboardSource), ct);
        return result switch
        {
            IntakeQueued queued => Results.Json(new EnqueuedBody("queued", queued.Id, queued.Repo, queued.Workbench, queued.BaseRef), statusCode: StatusCodes.Status201Created),
            IntakeAlreadyQueued already => Results.Json(new AlreadyQueuedBody("already_queued", already.ExistingId, already.Reason)),
            IntakeRefused { Kind: IntakeRefusal.RepoNotAllowed } refused => Error(StatusCodes.Status403Forbidden, refused.Reason),
            IntakeRefused { Kind: IntakeRefusal.UnknownWorkbench } refused => Error(StatusCodes.Status422UnprocessableEntity, refused.Reason),
            IntakeRefused refused => Error(StatusCodes.Status400BadRequest, refused.Reason),
            _ => Error(StatusCodes.Status500InternalServerError, "unexpected result"),
        };
    }

    private static async Task<IResult> Cancel(string id, ShiftQueue queue, CancellationToken ct)
    {
        if (!Guid.TryParse(id, out var shiftId) || await queue.GetAsync(shiftId, ct) is null)
        {
            return Error(StatusCodes.Status404NotFound, "no such shift");
        }

        return await queue.RequestCancelAsync(shiftId, ct) switch
        {
            CancelOutcome.Cancelled => Results.Json(new StatusBody("cancelled")),
            CancelOutcome.Requested => Results.Json(new StatusBody("cancel_requested"), statusCode: StatusCodes.Status202Accepted),
            _ => Error(StatusCodes.Status409Conflict, "the shift is not queued or running"),
        };
    }

    // ---- workbenches and health ----

    private static IResult Workbenches(PlatformConfig config) =>
        Results.Json(config.Workbenches.Values.OrderBy(w => w.Name, StringComparer.Ordinal).Select(WorkbenchBody.From).ToList());

    private static async Task<IResult> Health(ShiftQueue queue, CancellationToken ct)
    {
        var health = await queue.GetHealthAsync(ct);
        var ok = health.DatabaseReachable && health.MigrationsApplied;
        return Results.Json(new HealthBody(
            ok ? "ok" : "degraded",
            new DatabaseBody(health.DatabaseReachable, health.MigrationsApplied, health.LatestMigration),
            new DispatcherBody(health.DispatcherHeartbeatAgeSeconds, health.Active),
            health.Queued,
            [.. health.PausedAccounts.Select(a => new PausedBody(a.Name, a.Until, a.Reason))]));
    }

    // ---- bodies ----

    public sealed record ErrorBody(string Error);

    public sealed record StatusBody(string Status);

    public sealed record EnqueueBody(string? Repo, int? Issue);

    public sealed record EnqueuedBody(string Status, Guid Id, string Repo, string Workbench, string BaseRef);

    public sealed record AlreadyQueuedBody(string Status, Guid? Id, string Reason);

    public sealed record ShiftPageBody(IReadOnlyList<ShiftBody> Items, Guid? Next);

    public sealed record ShiftBody(
        Guid Id,
        string Repo,
        int Issue,
        string State,
        string Workbench,
        string BaseRef,
        string? BaseSha,
        string Source,
        int Attempt,
        bool CancelRequested,
        string? Reason,
        string? PrUrl,
        DateTimeOffset QueuedAt,
        DateTimeOffset? FinishedAt)
    {
        public static ShiftBody From(Shift s) => new(
            s.Id, s.Repo, s.Issue, s.State, s.Workbench, s.BaseRef, s.BaseSha, s.Source, s.Attempt, s.CancelRequested, s.Reason, s.PrUrl, s.QueuedAt, s.FinishedAt);
    }

    public sealed record EventBody(long Id, DateTimeOffset At, string Kind, JsonElement Data)
    {
        public static EventBody From(ShiftEvent e)
        {
            using var document = JsonDocument.Parse(e.Json);
            return new EventBody(e.Id, e.At, e.Kind, document.RootElement.Clone());
        }
    }

    public sealed record ShiftDetailBody(ShiftBody Shift, IReadOnlyList<EventBody> Events, bool EventsTruncated, ArtifactsBody? Artifacts);

    public sealed record ArtifactsBody(
        string? Summary,
        IReadOnlyList<ChangedFile> ChangedFiles,
        int ChangedFilesTotal,
        string? Verdict,
        IReadOnlyList<string> VerdictReasons,
        string? PrUrl,
        TranscriptInfo Transcript)
    {
        public static ArtifactsBody From(ShiftArtifacts a) => new(
            a.Summary, a.ChangedFiles, a.ChangedFilesTotal, a.Verdict, a.VerdictReasons, a.PrUrl, new TranscriptInfo(a.HasTranscript, a.TranscriptLines, a.TranscriptBytes, a.TranscriptTruncated));
    }

    public sealed record TranscriptInfo(bool Available, int Lines, int Bytes, bool Truncated);

    public sealed record TranscriptBody(int From, IReadOnlyList<string> Lines, int Total, int? Next, bool Truncated, int Bytes);

    /// <summary>A workbench profile as the dashboard may see it: the names of its credentials, never a value or where one comes from.</summary>
    public sealed record WorkbenchBody(
        string Name,
        string Agent,
        string? Auth,
        IReadOnlyList<string> Credentials,
        string Image,
        long MemoryBytes,
        double Cpus,
        int Pids,
        long WorkspaceBytes,
        int TimeoutSeconds,
        bool Internal,
        bool Usable,
        string? UnusableReason)
    {
        public static WorkbenchBody From(WorkbenchProfile w) => new(
            w.Name, w.Agent, w.Auth, [.. w.Credentials], w.Image, w.MemoryBytes, w.Cpus, w.Pids, w.WorkspaceBytes, (int)w.Timeout.TotalSeconds, w.Internal, w.Usable, w.UnusableReason);
    }

    public sealed record HealthBody(string Status, DatabaseBody Database, DispatcherBody Dispatcher, int Queued, IReadOnlyList<PausedBody> PausedAccounts);

    public sealed record DatabaseBody(bool Reachable, bool MigrationsApplied, string? LatestMigration);

    public sealed record DispatcherBody(double? HeartbeatAgeSeconds, int ActiveShifts);

    public sealed record PausedBody(string Name, DateTimeOffset Until, string? Reason);
}
