using System.Text.RegularExpressions;
using Nightshift.Core.Config;

namespace Nightshift.Queue.Intake;

/// <summary>A request to queue an issue, from any intake path (webhook, poller, CLI).</summary>
/// <param name="Repo">owner/name. Compared case-insensitively with the allow-list and stored lower-cased.</param>
/// <param name="Issue">The issue number.</param>
/// <param name="Source">"webhook", "poller" or "cli", stored on the shift.</param>
/// <param name="LabelEventId">What identifies this approval: a delivery id or GitHub's label event id. Null for the CLI.</param>
/// <param name="Workbench">Overrides the repo's workbench (the CLI's <c>--workbench</c>). Null uses the config.</param>
/// <param name="BaseRef">Overrides the repo's base branch (the CLI's <c>--base</c>). Null uses the config.</param>
public sealed record IntakeRequest(string Repo, int Issue, string Source, string? LabelEventId = null, string? Workbench = null, string? BaseRef = null);

public abstract record IntakeResult;

/// <summary>The issue was put in the queue with this workbench, base and trust (from the repo's entry in nightshift.yml).</summary>
public sealed record IntakeQueued(Guid Id, string Repo, string Workbench, string BaseRef, RepoTrust Trust) : IntakeResult;

/// <summary>An equal shift already exists, so nothing was queued. Not an error.</summary>
public sealed record IntakeAlreadyQueued(Guid? ExistingId, string Reason) : IntakeResult;

/// <summary>The issue may not be queued. The reason is fixed text (never the request's text) and safe to log or return.</summary>
public sealed record IntakeRefused(IntakeRefusal Kind, string Reason) : IntakeResult;

public enum IntakeRefusal
{
    /// <summary>The repo name or issue number is not well formed.</summary>
    Malformed,

    /// <summary>The repo is not in <c>poller.repos</c>, the allow-list for every intake path.</summary>
    RepoNotAllowed,

    /// <summary>The requested workbench is not defined in nightshift.yml.</summary>
    UnknownWorkbench,
}

/// <summary>
/// The one place that decides whether an issue may be queued and with which workbench and base: the repo must be in
/// <c>poller.repos</c> (the allow-list for the webhook, the poller and the CLI alike), and the workbench and base come
/// from that entry unless the caller overrides them. The request's own text decides nothing else.
/// <para>
/// Trust is returned, not enforced here: whether the agent runs on the host is a property of the Dispatcher's sandbox
/// backend, which intake cannot see. The Dispatcher refuses a <c>trust: sandbox</c> repo when it can only run in host
/// mode, at claim time (ADR 0005).
/// </para>
/// </summary>
public sealed partial class IntakeService
{
    private readonly PlatformConfig _config;
    private readonly IShiftEnqueuer _queue;

    public IntakeService(PlatformConfig config, IShiftEnqueuer queue)
    {
        ArgumentNullException.ThrowIfNull(config);
        ArgumentNullException.ThrowIfNull(queue);
        _config = config;
        _queue = queue;
    }

    /// <summary>True for a name that looks like <c>owner/name</c>. <c>\z</c>, not <c>$</c>, so a trailing newline is refused.</summary>
    public static bool IsRepoName(string? repo) => repo is not null && RepoName().IsMatch(repo);

    /// <summary>
    /// Whether the request may be queued at all, without touching the queue: null if it may, else the refusal. The CLI uses
    /// this to refuse before it opens a database connection; <see cref="SubmitAsync"/> makes the same check first.
    /// </summary>
    public IntakeRefused? Check(IntakeRequest request) => Plan(request, out _, out _, out _);

    public async Task<IntakeResult> SubmitAsync(IntakeRequest request, CancellationToken cancellationToken = default)
    {
        if (Plan(request, out var repo, out var workbench, out var baseRef) is { } refused)
        {
            return refused;
        }

        var result = await _queue.EnqueueAsync(
            new EnqueueRequest(repo!.Name, request.Issue, workbench!.Account, workbench.Name, request.Source, baseRef!, request.LabelEventId),
            cancellationToken);
        return result switch
        {
            Enqueued queued => new IntakeQueued(queued.Id, repo.Name.ToLowerInvariant(), workbench.Name, baseRef!, repo.Trust),
            Duplicate duplicate => new IntakeAlreadyQueued(duplicate.ExistingId, duplicate.Reason),
            _ => throw new InvalidOperationException("the queue returned an unknown result"),
        };
    }

    private IntakeRefused? Plan(IntakeRequest request, out PollerRepo? repo, out WorkbenchProfile? workbench, out string? baseRef)
    {
        ArgumentNullException.ThrowIfNull(request);
        repo = null;
        workbench = null;
        baseRef = null;
        if (!IsRepoName(request.Repo) || request.Issue < 1)
        {
            return new IntakeRefused(IntakeRefusal.Malformed, "the repo or the issue number is not well formed");
        }

        repo = _config.FindRepo(request.Repo);
        if (repo is null)
        {
            return new IntakeRefused(IntakeRefusal.RepoNotAllowed, "the repo is not in poller.repos (the allow-list)");
        }

        var workbenchName = request.Workbench ?? repo.Workbench;
        if (!_config.Workbenches.TryGetValue(workbenchName, out workbench))
        {
            return new IntakeRefused(IntakeRefusal.UnknownWorkbench, $"the workbench \"{workbenchName}\" is not defined in nightshift.yml");
        }

        baseRef = request.BaseRef ?? repo.Base;
        return null;
    }

    [GeneratedRegex(@"^(?!\.{1,2}/)[A-Za-z0-9_.-]{1,100}/(?!\.{1,2}\z)[A-Za-z0-9_.-]{1,100}\z")]
    private static partial Regex RepoName();
}
