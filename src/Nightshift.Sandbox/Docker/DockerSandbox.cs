using System.Collections.Concurrent;
using System.Net;
using System.Text;
using Docker.DotNet;
using Docker.DotNet.Models;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace Nightshift.Sandbox.Docker;

/// <summary>Settings of the Docker backend that tests and operators may change; the defaults are the floor.</summary>
public sealed class DockerSandboxOptions
{
    /// <summary>How long cleanup (removing the container and the volumes) may take. It does not stop for a cancelled run.</summary>
    public TimeSpan CleanupTimeout { get; set; } = TimeSpan.FromSeconds(60);

    /// <summary>The most of each of stdout and stderr that is kept (the end of it).</summary>
    public int LogTailBytes { get; set; } = 64 * 1024;

    /// <summary>The user the workbench runs as. Must be numeric, not root, and the owner of the files the image keeps for it.</summary>
    public string User { get; set; } = HardeningPolicy.DefaultUser;
}

/// <summary>
/// Runs a shift in a Docker container (ISandbox for slice 4). One run per container name, <c>nightshift-&lt;shift&gt;-a&lt;attempt&gt;</c>:
/// concurrent calls for the same name share the run, a container left by an earlier call with matching labels is adopted, and
/// the container and both volumes are removed on every exit path. The create request goes through <see cref="HardeningPolicy"/>
/// first, so a request that breaks the floor is never sent. No host path is bind-mounted: the input is uploaded as an archive
/// before the container starts and the output is read back as an archive after it stops.
/// </summary>
public sealed partial class DockerSandbox : ISandbox, IDisposable
{
    private readonly IDockerClient _client;
    private readonly bool _ownsClient;
    private readonly ILogger _log;
    private readonly DockerSandboxOptions _options;
    private readonly ConcurrentDictionary<string, Lazy<Run>> _runs = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, SemaphoreSlim> _networkLocks = new(StringComparer.Ordinal);

    public DockerSandbox(IDockerClient client, DockerSandboxOptions? options = null, ILogger? log = null, bool ownsClient = false)
    {
        ArgumentNullException.ThrowIfNull(client);
        _client = client;
        _ownsClient = ownsClient;
        _options = options ?? new DockerSandboxOptions();
        _log = log ?? NullLogger.Instance;
    }

    public SandboxKind Kind => SandboxKind.Isolated;

    /// <summary>The Docker client, for the reaper and tests.</summary>
    public IDockerClient Client => _client;

    /// <summary>Connects to the endpoint with no client-side timeout (waits are bounded by the run's own timeout).</summary>
    public static IDockerClient CreateClient(Uri endpoint)
    {
        ArgumentNullException.ThrowIfNull(endpoint);
        return new DockerClientBuilder().WithEndpoint(endpoint).WithTimeout(Timeout.InfiniteTimeSpan).Build();
    }

    public static DockerSandbox Connect(string? dockerHost, DockerSandboxOptions? options = null, ILogger? log = null) =>
        new(CreateClient(DockerEndpoint.Resolve(dockerHost)), options, log, ownsClient: true);

    /// <summary>Fails with a clear message if the Docker API does not answer.</summary>
    /// <exception cref="SandboxException">Docker is unreachable.</exception>
    public async Task PingAsync(CancellationToken cancellationToken)
    {
        try
        {
            await _client.System.PingAsync(cancellationToken);
        }
        catch (Exception e) when (IsDockerFailure(e))
        {
            throw new SandboxException($"the Docker API did not answer ({e.GetType().Name}: {FirstLine(e.Message)}). Is Docker running, and is DOCKER_HOST right?", e);
        }
    }

    public async Task<SandboxOutcome> RunAsync(SandboxRequest request, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (!Nightshift.Core.ShiftId.IsValid(request.ShiftId) || request.Attempt < 1)
        {
            throw new SandboxException("the shift id or attempt is not valid for a container name");
        }

        var names = WorkbenchNames.For(request.ShiftId, request.Attempt, request.Workbench.Name);
        Run run;
        while (true)
        {
            var lazy = _runs.GetOrAdd(names.Container, _ => new Lazy<Run>(() => StartRun(request, names), LazyThreadSafetyMode.ExecutionAndPublication));
            run = lazy.Value;
            lock (run)
            {
                if (!run.Finished)
                {
                    run.Waiters++;
                    break;
                }
            }

            // That run is over and about to be removed from the map: start a fresh one.
            _runs.TryRemove(new KeyValuePair<string, Lazy<Run>>(names.Container, lazy));
        }

        try
        {
            return await run.Task.WaitAsync(cancellationToken);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            var last = false;
            lock (run)
            {
                run.Waiters--;
                last = run.Waiters == 0 && !run.Finished;
            }

            if (last)
            {
                await run.Cts.CancelAsync();
            }

            // Cleanup happens before the cancellation reaches the caller.
            try
            {
                await run.Task.WaitAsync(_options.CleanupTimeout * 2, CancellationToken.None);
            }
            catch (Exception e) when (e is OperationCanceledException or TimeoutException or SandboxException)
            {
                // The run ended by the cancel, or cleanup is still going; the reaper is the backstop.
            }

            throw;
        }
    }

    public async Task CancelAsync(string shiftId, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(shiftId);
        var local = false;
        foreach (var lazy in _runs.Values.Where(l => l.IsValueCreated))
        {
            var run = lazy.Value;
            if (run.ShiftId == shiftId && !run.Finished)
            {
                local = true;
                run.CancelRequested = true;
                await run.Cts.CancelAsync();
            }
        }

        if (local)
        {
            return;
        }

        // Not a run of this process: a container another process (or an earlier one) left running for this shift.
        IList<ContainerListResponse> containers;
        try
        {
            containers = await _client.Containers.ListContainersAsync(
                new ContainersListParameters
                {
                    All = false,
                    Filters = new Dictionary<string, IDictionary<string, bool>>
                    {
                        ["label"] = new Dictionary<string, bool>
                        {
                            [$"{HardeningPolicy.ManagedLabel}=true"] = true,
                            [$"{HardeningPolicy.ShiftLabel}={shiftId}"] = true,
                        },
                    },
                },
                cancellationToken);
        }
        catch (Exception e) when (IsDockerFailure(e))
        {
            throw Wrap(e, "list the containers of the shift");
        }

        foreach (var container in containers)
        {
            try
            {
                await _client.Containers.KillContainerAsync(container.ID, new ContainerKillParameters { Signal = "SIGKILL" }, cancellationToken);
            }
            catch (DockerApiException e) when (e.StatusCode is HttpStatusCode.NotFound or HttpStatusCode.Conflict)
            {
                // Already gone or stopped.
            }
        }
    }

    public void Dispose()
    {
        foreach (var gate in _networkLocks.Values)
        {
            gate.Dispose();
        }

        if (_ownsClient)
        {
            _client.Dispose();
        }
    }

    private Run StartRun(SandboxRequest request, WorkbenchNames names)
    {
        var run = new Run(request.ShiftId, names.Container);
        run.Task = Task.Run(() => ExecuteAsync(run, request, names), CancellationToken.None);
        return run;
    }

    private async Task<SandboxOutcome> ExecuteAsync(Run run, SandboxRequest request, WorkbenchNames names)
    {
        var owned = new Owned();
        try
        {
            var token = run.Cts.Token;
            token.ThrowIfCancellationRequested();

            // The floor first: the request is built and judged before anything is sent to Docker.
            var spec = WorkbenchContainer.Create(request, names, _options.User);
            Refuse(HardeningPolicy.Validate(spec), "the workbench create request");

            var (containerId, startedAt) = await CreateOrAdoptAsync(request, names, spec, owned, token);
            return await FinishAsync(run, request, containerId, startedAt, token);
        }
        catch (OperationCanceledException) when (run.Cts.IsCancellationRequested && run.CancelRequested)
        {
            return new SandboxOutcome(null, false, false, true, string.Empty, string.Empty, new Dictionary<string, byte[]>(), []);
        }
        catch (Exception e) when (e is not (OperationCanceledException or SandboxException) && IsDockerFailure(e))
        {
            throw Wrap(e, "run the workbench");
        }
        finally
        {
            await CleanUpAsync(names, owned);
            lock (run)
            {
                run.Finished = true;
            }

            if (_runs.TryGetValue(names.Container, out var current) && current.IsValueCreated && ReferenceEquals(current.Value, run))
            {
                _runs.TryRemove(new KeyValuePair<string, Lazy<Run>>(names.Container, current));
            }
        }
    }

    private async Task<(string Id, DateTimeOffset? StartedAt)> CreateOrAdoptAsync(
        SandboxRequest request,
        WorkbenchNames names,
        CreateContainerParameters spec,
        Owned owned,
        CancellationToken ct)
    {
        var existing = await InspectOrNullAsync(names.Container, ct);
        if (existing is not null)
        {
            if (!LabelsMatch(existing.Config?.Labels, request))
            {
                throw new SandboxException($"a container named {names.Container} exists but was not made for this shift (its labels differ); it was left alone");
            }

            owned.Container = true;
            owned.Volumes.Add(names.InputVolume);
            owned.Volumes.Add(names.OutputVolume);
            if (existing.State?.Status is "created" or "removing" or "dead")
            {
                // It never started, so what was uploaded into it is unknown: start over.
                await RemoveContainerAsync(names.Container, CancellationToken.None);
                existing = null;
            }
            else
            {
                LogAdopted(names.Container, existing.State?.Status ?? "unknown");
                return (existing.ID, ParseTime(existing.State?.StartedAt));
            }
        }

        if (!request.Workbench.NoNetwork)
        {
            // A workbench with no network (the eval judge) has no network object to make: the container starts with only a loopback interface.
            await EnsureNetworkAsync(request.Workbench, ct);
        }

        await EnsureVolumeAsync(names.InputVolume, request, ct);
        owned.Volumes.Add(names.InputVolume);
        await EnsureVolumeAsync(names.OutputVolume, request, ct);
        owned.Volumes.Add(names.OutputVolume);
        await LoadInputAsync(request, names, ct);

        CreateContainerResponse created;
        try
        {
            created = await _client.Containers.CreateContainerAsync(spec, ct);
        }
        catch (DockerApiException e) when (e.StatusCode == HttpStatusCode.NotFound)
        {
            throw new SandboxException(
                $"the image {request.Workbench.Image} is not present on the Docker host, and the sandbox never pulls; build it (images/workbench/build.sh) or pull it first",
                e);
        }

        owned.Container = true;
        try
        {
            await _client.Containers.StartContainerAsync(created.ID, new ContainerStartParameters(), ct);
        }
        catch (DockerApiException e)
        {
            throw Wrap(e, "start the workbench");
        }

        return (created.ID, DateTimeOffset.UtcNow);
    }

    private async Task<SandboxOutcome> FinishAsync(Run run, SandboxRequest request, string id, DateTimeOffset? startedAt, CancellationToken ct)
    {
        var elapsed = startedAt is null ? TimeSpan.Zero : DateTimeOffset.UtcNow - startedAt.Value;
        var remaining = request.Timeout - elapsed;
        var timedOut = false;
        var cancelled = false;
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(remaining > TimeSpan.Zero ? remaining : TimeSpan.Zero);
        try
        {
            await _client.Containers.WaitContainerAsync(id, timeout.Token);
        }
        catch (OperationCanceledException)
        {
            if (ct.IsCancellationRequested)
            {
                if (!run.CancelRequested)
                {
                    // Every caller left: stop the container, then let the cancellation travel.
                    await KillAndWaitAsync(id);
                    throw;
                }

                cancelled = true;
            }
            else
            {
                timedOut = true;
            }

            await KillAndWaitAsync(id);
        }

        using var cleanup = new CancellationTokenSource(_options.CleanupTimeout);
        var state = (await _client.Containers.InspectContainerAsync(id, cleanup.Token)).State
            ?? throw new SandboxException("Docker did not report the state of the workbench container");
        var (stdout, stderr) = await ReadLogsAsync(id, cleanup.Token);
        if (cancelled)
        {
            return new SandboxOutcome(null, false, false, true, stdout, stderr, new Dictionary<string, byte[]>(), []);
        }

        var (files, truncated, problem) = await ReadOutputAsync(id, cleanup.Token);
        if (problem is not null)
        {
            stderr = $"[nightshift] {problem}\n{stderr}";
        }

        return new SandboxOutcome((int)state.ExitCode, timedOut, state.OOMKilled, false, stdout, stderr, files, truncated);
    }

    private async Task KillAndWaitAsync(string id)
    {
        using var cleanup = new CancellationTokenSource(_options.CleanupTimeout);
        try
        {
            await _client.Containers.KillContainerAsync(id, new ContainerKillParameters { Signal = "SIGKILL" }, cleanup.Token);
        }
        catch (DockerApiException e) when (e.StatusCode is HttpStatusCode.NotFound or HttpStatusCode.Conflict)
        {
            // Already stopped.
        }

        try
        {
            await _client.Containers.WaitContainerAsync(id, cleanup.Token);
        }
        catch (DockerApiException e) when (e.StatusCode == HttpStatusCode.NotFound)
        {
            // Removed under us.
        }
    }

    private async Task<(IReadOnlyDictionary<string, byte[]> Files, IReadOnlyList<string> Truncated, string? Problem)> ReadOutputAsync(string id, CancellationToken ct)
    {
        try
        {
            var archive = await _client.Containers.GetArchiveFromContainerAsync(id, new ContainerPathStatParameters { Path = HardeningPolicy.OutputMount }, false, ct);
            var tar = archive.Stream ?? throw new SandboxException("Docker returned no archive for the output directory");
            await using (tar)
            {
                // Docker names the entries after the directory it archived: out/result.json.
                var read = await OutputArchiveReader.ReadAsync(tar, "out", ct);
                return (read.Files, read.Truncated, null);
            }
        }
        catch (OutputArchiveException e)
        {
            return (new Dictionary<string, byte[]>(), [], $"the output was refused: {e.Message}");
        }
        catch (DockerApiException e) when (e.StatusCode == HttpStatusCode.NotFound)
        {
            return (new Dictionary<string, byte[]>(), [], "there was no output directory to read");
        }
    }

    private async Task<(string Stdout, string Stderr)> ReadLogsAsync(string id, CancellationToken ct)
    {
        var stdout = new TailBuffer(_options.LogTailBytes);
        var stderr = new TailBuffer(_options.LogTailBytes);
        try
        {
            using var stream = await _client.Containers.GetContainerLogsAsync(
                id,
                new ContainerLogsParameters { ShowStdout = true, ShowStderr = true, Follow = false },
                ct);
            var buffer = new byte[8192];
            while (true)
            {
                var read = await stream.ReadOutputAsync(buffer, 0, buffer.Length, ct);
                if (read.EOF)
                {
                    break;
                }

                if (read.Count == 0)
                {
                    continue;
                }

                (read.Target == MultiplexedStream.TargetStream.StandardError ? stderr : stdout).Write(buffer, read.Count);
            }
        }
        catch (DockerApiException e) when (e.StatusCode == HttpStatusCode.NotFound)
        {
            // No logs: the container is gone.
        }

        return (stdout.ToString(), stderr.ToString());
    }

    private async Task LoadInputAsync(SandboxRequest request, WorkbenchNames names, CancellationToken ct)
    {
        var loader = WorkbenchContainer.CreateLoader(request, names);
        Refuse(HardeningPolicy.ValidateLoader(loader), "the loader create request");
        var tempInput = Path.GetTempFileName();
        var tempOut = Path.GetTempFileName();
        var loaderCreated = false;
        try
        {
            await using (var file = new FileStream(tempInput, FileMode.Create, FileAccess.Write, FileShare.None))
            {
                await InputArchive.WriteInputAsync(file, request.InputJson, request.Checkout.BareRepoPath, request.ExtraInputFiles, ct);
            }

            await using (var file = new FileStream(tempOut, FileMode.Create, FileAccess.Write, FileShare.None))
            {
                await InputArchive.WriteOutputRootAsync(file, ct);
            }

            try
            {
                await _client.Containers.CreateContainerAsync(loader, ct);
                loaderCreated = true;
            }
            catch (DockerApiException e) when (e.StatusCode == HttpStatusCode.NotFound)
            {
                throw new SandboxException(
                    $"the image {request.Workbench.Image} is not present on the Docker host, and the sandbox never pulls; build it (images/workbench/build.sh) or pull it first",
                    e);
            }

            await UploadAsync(names.Loader, HardeningPolicy.InputMount, tempInput, ct);
            await UploadAsync(names.Loader, "/", tempOut, ct);
        }
        finally
        {
            File.Delete(tempInput);
            File.Delete(tempOut);
            if (loaderCreated)
            {
                await RemoveContainerAsync(names.Loader, CancellationToken.None);
            }
        }
    }

    private async Task UploadAsync(string container, string path, string archiveFile, CancellationToken ct)
    {
        await using var stream = new FileStream(archiveFile, FileMode.Open, FileAccess.Read, FileShare.Read, 81920, useAsync: true);
        await _client.Containers.ExtractArchiveToContainerAsync(container, new CopyToContainerParameters { Path = path }, stream, ct);
    }

    private async Task EnsureNetworkAsync(Nightshift.Core.Config.WorkbenchProfile profile, CancellationToken ct)
    {
        var request = WorkbenchContainer.CreateNetwork(profile);
        Refuse(HardeningPolicy.ValidateNetwork(request), "the network create request");
        var gate = _networkLocks.GetOrAdd(request.Name, _ => new SemaphoreSlim(1, 1));
        await gate.WaitAsync(ct);
        try
        {
            NetworkResponse? network = null;
            try
            {
                network = await _client.Networks.InspectNetworkAsync(request.Name, ct);
            }
            catch (DockerApiException e) when (e.StatusCode == HttpStatusCode.NotFound)
            {
                // Created below.
            }

            if (network is null)
            {
                await _client.Networks.CreateNetworkAsync(request, ct);
                network = await _client.Networks.InspectNetworkAsync(request.Name, ct);
            }

            if (network.Labels is null || !network.Labels.TryGetValue(HardeningPolicy.ManagedLabel, out var managed) || managed != "true")
            {
                throw new SandboxException($"a network named {request.Name} exists but is not a Nightshift one (no {HardeningPolicy.ManagedLabel} label); it was left alone");
            }

            if (network.Internal != profile.Internal)
            {
                throw new SandboxException(
                    $"the network {request.Name} exists with internal={network.Internal.ToString().ToLowerInvariant()} but the workbench is configured with internal={profile.Internal.ToString().ToLowerInvariant()}; remove the network so it is recreated");
            }
        }
        finally
        {
            gate.Release();
        }
    }

    private async Task EnsureVolumeAsync(string name, SandboxRequest request, CancellationToken ct)
    {
        var create = WorkbenchContainer.CreateVolume(name, request.ShiftId, request.Attempt, request.Workbench.Name);
        Refuse(HardeningPolicy.ValidateVolume(create), "the volume create request");
        var volume = await _client.Volumes.CreateAsync(create, ct);
        if (volume.Labels is null
            || !volume.Labels.TryGetValue(HardeningPolicy.ManagedLabel, out var managed)
            || managed != "true"
            || !volume.Labels.TryGetValue(HardeningPolicy.ShiftLabel, out var shift)
            || shift != request.ShiftId)
        {
            throw new SandboxException($"a volume named {name} exists but was not made for this shift; it was left alone");
        }
    }

    private async Task CleanUpAsync(WorkbenchNames names, Owned owned)
    {
        if (!owned.Container && owned.Volumes.Count == 0)
        {
            return;
        }

        // A cancelled shift still cleans up: this token is its own.
        using var cleanup = new CancellationTokenSource(_options.CleanupTimeout);
        try
        {
            if (owned.Container)
            {
                await RemoveContainerAsync(names.Container, cleanup.Token);
            }

            await RemoveContainerAsync(names.Loader, cleanup.Token);
            foreach (var volume in owned.Volumes)
            {
                await RemoveVolumeAsync(volume, cleanup.Token);
            }
        }
        catch (Exception e) when (e is not OutOfMemoryException)
        {
            // The reaper removes what is left once it is old enough.
            LogCleanupFailed(e, names.Container);
        }
    }

    private async Task RemoveContainerAsync(string name, CancellationToken ct)
    {
        try
        {
            await _client.Containers.RemoveContainerAsync(name, new ContainerRemoveParameters { Force = true, RemoveVolumes = false }, ct);
        }
        catch (DockerApiException e) when (e.StatusCode == HttpStatusCode.NotFound)
        {
            // Not there.
        }
    }

    private async Task RemoveVolumeAsync(string name, CancellationToken ct)
    {
        try
        {
            await _client.Volumes.RemoveAsync(name, true, ct);
        }
        catch (DockerApiException e) when (e.StatusCode == HttpStatusCode.NotFound)
        {
            // Not there.
        }
    }

    private async Task<ContainerInspectResponse?> InspectOrNullAsync(string name, CancellationToken ct)
    {
        try
        {
            return await _client.Containers.InspectContainerAsync(name, ct);
        }
        catch (DockerApiException e) when (e.StatusCode == HttpStatusCode.NotFound)
        {
            return null;
        }
    }

    private static bool LabelsMatch(IDictionary<string, string>? labels, SandboxRequest request) =>
        labels is not null
        && labels.TryGetValue(HardeningPolicy.ManagedLabel, out var managed) && managed == "true"
        && labels.TryGetValue(HardeningPolicy.ShiftLabel, out var shift) && shift == request.ShiftId
        && labels.TryGetValue(HardeningPolicy.AttemptLabel, out var attempt) && attempt == request.Attempt.ToString(System.Globalization.CultureInfo.InvariantCulture)
        && labels.TryGetValue(HardeningPolicy.WorkbenchLabel, out var workbench) && workbench == request.Workbench.Name;

    private static void Refuse(IReadOnlyList<string> violations, string what)
    {
        if (violations.Count > 0)
        {
            throw new SandboxException($"{what} breaks the hardening floor, so nothing was started: {string.Join("; ", violations)}");
        }
    }

    private static DateTimeOffset? ParseTime(string? text) =>
        DateTimeOffset.TryParse(text, System.Globalization.CultureInfo.InvariantCulture, System.Globalization.DateTimeStyles.AssumeUniversal, out var time) && time.Year > 1
            ? time
            : null;

    private static bool IsDockerFailure(Exception e) =>
        e is DockerApiException or HttpRequestException or IOException or TimeoutException or System.Net.Sockets.SocketException
        || (e is AggregateException aggregate && aggregate.InnerExceptions.Count > 0 && aggregate.InnerExceptions.All(IsDockerFailure));

    private static SandboxException Wrap(Exception e, string doing) =>
        new($"Docker could not {doing}: {FirstLine(e is DockerApiException api ? $"{(int)api.StatusCode} {api.ResponseBody}" : e.Message)}", e);

    private static string FirstLine(string text)
    {
        var line = text.Split('\n', 2)[0].Trim();
        return line.Length > 300 ? line[..300] + "..." : line;
    }

    [LoggerMessage(Level = LogLevel.Information, Message = "Adopted the existing container {Container} (state {State})")]
    private partial void LogAdopted(string container, string state);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Cleaning up after {Container} failed; the reaper will remove what is left")]
    private partial void LogCleanupFailed(Exception exception, string container);

    private sealed class Run(string shiftId, string name)
    {
        public string ShiftId { get; } = shiftId;

        public string Name { get; } = name;

        public CancellationTokenSource Cts { get; } = new();

        public Task<SandboxOutcome> Task { get; set; } = null!;

        public int Waiters;

        public bool Finished;

        public volatile bool CancelRequested;
    }

    private sealed class Owned
    {
        public bool Container;

        public HashSet<string> Volumes { get; } = [];
    }

    /// <summary>Keeps the last N bytes written to it.</summary>
    private sealed class TailBuffer(int limit)
    {
        private byte[] _data = [];

        public void Write(byte[] buffer, int count)
        {
            var combined = new byte[Math.Min(_data.Length + count, limit)];
            var keepOld = Math.Max(0, combined.Length - count);
            Buffer.BlockCopy(_data, _data.Length - keepOld, combined, 0, keepOld);
            Buffer.BlockCopy(buffer, count - (combined.Length - keepOld), combined, keepOld, combined.Length - keepOld);
            _data = combined;
        }

        public override string ToString() => Encoding.UTF8.GetString(_data);
    }
}
