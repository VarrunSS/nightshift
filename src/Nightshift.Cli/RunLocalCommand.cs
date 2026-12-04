using System.ComponentModel;
using System.Diagnostics;
using System.Text.RegularExpressions;
using Nightshift.Core;
using Nightshift.Core.Git;

namespace Nightshift.Cli;

/// <summary>
/// <c>nightshift run-local</c>: one shift in host mode. A temp clone of the repo, the agent host as
/// a child process, and the output copied to docs/scratch/shifts/&lt;id&gt;.
/// </summary>
public static partial class RunLocalCommand
{
    public const string HostModeWarning =
        "WARNING: host mode is not a sandbox. The agent runs as you, on your own claude login, with permissions bypassed. Use it only on repos and issues you trust.";

    private const long MaxIssueFileBytes = 512 * 1024;

    /// <param name="options">What to run.</param>
    /// <param name="stdout">Where the summary and the agent host's output go.</param>
    /// <param name="stderr">Where progress and errors go.</param>
    /// <param name="cancellationToken">Stops the shift.</param>
    /// <param name="hostEnv">
    /// Changes to the agent host's environment on top of the parent's: a value sets a variable and null removes it. Used by
    /// <c>eval run --agent fake</c> to point the adapter at the fake CLI and to drop the variables the credential check refuses.
    /// </param>
    public static async Task<int> ExecuteAsync(
        RunLocalOptions options,
        TextWriter stdout,
        TextWriter stderr,
        CancellationToken cancellationToken,
        IReadOnlyDictionary<string, string?>? hostEnv = null)
    {
        string? tempRoot = null;
        try
        {
            // The checks below read only. Nothing is cloned or started until all of them pass.
            var repoPath = Path.GetFullPath(options.Repo);
            if (!Directory.Exists(repoPath))
            {
                return await FailAsync(stderr, $"--repo {repoPath} is not a directory");
            }

            var inside = await GitRunner.RunAsync(repoPath, ["rev-parse", "--is-inside-work-tree"], cancellationToken: cancellationToken);
            if (!inside.Succeeded || inside.StdOut.Trim() != "true")
            {
                return await FailAsync(stderr, $"--repo {repoPath} is not a git work tree");
            }

            var topLevel = Path.GetFullPath(await GitRunner.RunOrThrowAsync(repoPath, ["rev-parse", "--show-toplevel"], cancellationToken: cancellationToken));

            var issuePath = Path.GetFullPath(options.Issue);
            if (!File.Exists(issuePath))
            {
                return await FailAsync(stderr, $"--issue {issuePath} does not exist");
            }

            if (new FileInfo(issuePath).Length > MaxIssueFileBytes)
            {
                return await FailAsync(stderr, $"--issue {issuePath} is larger than {MaxIssueFileBytes / 1024} KiB");
            }

            if (!IssueFile.TryParse(await File.ReadAllTextAsync(issuePath, cancellationToken), out var issue, out var issueError))
            {
                return await FailAsync(stderr, $"{issuePath}: {issueError}");
            }

            var root = FindNightshiftRoot();
            if (root is null)
            {
                return await FailAsync(stderr, "cannot find the Nightshift repo (no Nightshift.slnx above this program); run it from a Nightshift checkout");
            }

            var baseSha = await ResolveBaseAsync(repoPath, options.Base, cancellationToken);
            if (baseSha is null)
            {
                return await FailAsync(stderr, $"cannot resolve --base {options.Base ?? "HEAD"} to a commit in {topLevel} (SHA-1 repos only)");
            }

            RepoContract contract;
            try
            {
                contract = await RepoContract.ReadFromBaseAsync(topLevel, baseSha, cancellationToken);
            }
            catch (RepoContractException e)
            {
                await stderr.WriteLineAsync($"error: this repo cannot be worked on at commit {baseSha[..7]}:");
                foreach (var problem in e.Problems)
                {
                    await stderr.WriteLineAsync($"  - {problem}");
                }

                return ExitCodes.Machinery;
            }

            var hostMain = Path.Combine(root, "agent-host", "dist", "main.js");
            if (!File.Exists(hostMain))
            {
                return await FailAsync(stderr, "the agent host is not built; run: npx task build");
            }

            var shiftId = ShiftId.CreateLocal(DateTimeOffset.UtcNow);
            var destination = options.Out is null
                ? Path.Combine(root, "docs", "scratch", "shifts", shiftId)
                : Path.GetFullPath(options.Out);
            if (Directory.Exists(destination) && Directory.EnumerateFileSystemEntries(destination).Any())
            {
                return await FailAsync(stderr, $"the output directory {destination} is not empty");
            }

            await stderr.WriteLineAsync(HostModeWarning);
            if (await HasWorkingTreeChangesAsync(topLevel, cancellationToken))
            {
                await stderr.WriteLineAsync($"note: uncommitted changes in {topLevel} are not included; the shift starts from commit {baseSha[..7]}");
            }

            tempRoot = Path.Combine(Path.GetTempPath(), $"nightshift-{shiftId}");
            var cloneDir = Path.Combine(tempRoot, "repo");
            var inDir = Path.Combine(tempRoot, "in");
            var outDir = Path.Combine(tempRoot, "out");
            Directory.CreateDirectory(inDir);
            Directory.CreateDirectory(outDir);

            // Host mode: the owner wrote the issue and owns the repo, so the checkout happens here.
            // In sandbox mode the checkout moves into the workbench (ADR 0003), so the Dispatcher
            // never expands untrusted repo contents on the host. The clone runs with the repo's
            // hooks NOT disabled: the rehearsal must run them. Submodules are never fetched.
            await stderr.WriteLineAsync($"cloning {topLevel} at {baseSha[..7]}");
            await GitRunner.RunOrThrowAsync(
                null,
                ["clone", "--quiet", "--no-local", "--no-checkout", "--no-recurse-submodules", "--", topLevel, cloneDir],
                cancellationToken: cancellationToken);
            await GitRunner.RunOrThrowAsync(cloneDir, ["checkout", "--quiet", "--detach", baseSha], cancellationToken: cancellationToken);

            var input = new ShiftInput(
                shiftId,
                DisplayName(topLevel),
                await BaseRefNameAsync(repoPath, options.Base, baseSha, cancellationToken),
                baseSha,
                new IssueInput(options.Number, issue!.Title, issue.Body),
                contract.Commands,
                ShiftInput.DefaultAdapter,
                AuthModes.HostLogin,
                ShiftInput.DefaultMaxRehearsals);
            var inputPath = Path.Combine(inDir, "input.json");
            await File.WriteAllTextAsync(inputPath, ShiftJson.Serialize(input), cancellationToken);

            var hostExit = await RunAgentHostAsync(hostMain, root, inputPath, outDir, cloneDir, stdout, stderr, hostEnv, cancellationToken);
            if (hostExit is null)
            {
                return ExitCodes.Machinery;
            }

            var resultPath = Path.Combine(outDir, "result.json");
            if (!File.Exists(resultPath))
            {
                return await FailAsync(stderr, $"the agent host exited with code {hostExit} and wrote no result.json");
            }

            ShiftResult? result;
            try
            {
                result = ShiftJson.Deserialize<ShiftResult>(await File.ReadAllTextAsync(resultPath, cancellationToken));
            }
            catch (System.Text.Json.JsonException e)
            {
                return await FailAsync(stderr, $"result.json is not valid: {e.Message}");
            }

            if (result is null || result.ShiftId != shiftId)
            {
                return await FailAsync(stderr, "result.json does not belong to this shift");
            }

            CopyDirectory(outDir, destination);
            await stdout.WriteLineAsync(Summary(result, destination));
            if (result.Status == ShiftStatus.Failed && !string.IsNullOrEmpty(result.Reason))
            {
                await stdout.WriteLineAsync($"reason: {result.Reason}");
            }

            if (result.RateLimited)
            {
                await stdout.WriteLineAsync($"the agent hit a usage limit{(result.RateLimitResetsAt is null ? string.Empty : $"; it resets at {result.RateLimitResetsAt}")}");
            }

            return hostExit == ExitCodes.Machinery ? ExitCodes.Machinery : ExitCodeFor(result.Status);
        }
        catch (OperationCanceledException)
        {
            await stderr.WriteLineAsync("cancelled");
            return ExitCodes.Machinery;
        }
        catch (InvalidOperationException e)
        {
            return await FailAsync(stderr, e.Message);
        }
        catch (IOException e)
        {
            return await FailAsync(stderr, e.Message);
        }
        catch (UnauthorizedAccessException e)
        {
            return await FailAsync(stderr, e.Message);
        }
        finally
        {
            if (tempRoot is not null)
            {
                DeleteDirectory(tempRoot);
            }
        }
    }

    /// <summary>0 for a shift that finished, 1 for one that failed. Anything unrecognised counts as failed.</summary>
    public static int ExitCodeFor(string status) =>
        status is ShiftStatus.Changes or ShiftStatus.NoChanges ? ExitCodes.Success : ExitCodes.ShiftFailed;

    public static string Summary(ShiftResult result, string destination) =>
        $"shift {result.ShiftId}: {result.Status}, {result.Commits} commit(s) -> {destination}";

    /// <summary>The nearest directory above the program, or the current directory, that holds Nightshift.slnx.</summary>
    public static string? FindNightshiftRoot()
    {
        foreach (var start in new[] { AppContext.BaseDirectory, Directory.GetCurrentDirectory() })
        {
            for (var dir = new DirectoryInfo(start); dir is not null; dir = dir.Parent)
            {
                if (File.Exists(Path.Combine(dir.FullName, "Nightshift.slnx")))
                {
                    return dir.FullName;
                }
            }
        }

        return null;
    }

    /// <summary>True for a ref name the agent host accepts as base_ref (a plain branch or tag name).</summary>
    public static bool IsPlainRef(string name) =>
        PlainRef().IsMatch(name)
        && !name.Contains("..", StringComparison.Ordinal)
        && !name.Contains("//", StringComparison.Ordinal)
        && !name.EndsWith('/')
        && !name.EndsWith('.')
        && !name.EndsWith(".lock", StringComparison.Ordinal)
        && !name.Split('/').Any(part => part.StartsWith('.') || part.EndsWith(".lock", StringComparison.Ordinal));

    private static async Task<int> FailAsync(TextWriter stderr, string message)
    {
        await stderr.WriteLineAsync($"error: {message}");
        return ExitCodes.Machinery;
    }

    private static async Task<string?> ResolveBaseAsync(string repoPath, string? baseRef, CancellationToken cancellationToken)
    {
        var result = await GitRunner.RunAsync(repoPath, ["rev-parse", "--verify", "--quiet", $"{baseRef ?? "HEAD"}^{{commit}}"], cancellationToken: cancellationToken);
        var sha = result.StdOut.Trim();
        return result.Succeeded && FullSha().IsMatch(sha) ? sha : null;
    }

    /// <summary>A name for base_ref that the agent host accepts: the given ref if it is a plain name, else the branch, else the commit.</summary>
    private static async Task<string> BaseRefNameAsync(string repoPath, string? baseRef, string baseSha, CancellationToken cancellationToken)
    {
        if (baseRef is not null)
        {
            return IsPlainRef(baseRef) ? baseRef : baseSha;
        }

        var branch = await GitRunner.RunAsync(repoPath, ["symbolic-ref", "--short", "-q", "HEAD"], cancellationToken: cancellationToken);
        var name = branch.StdOut.Trim();
        return branch.Succeeded && IsPlainRef(name) ? name : baseSha;
    }

    private static async Task<bool> HasWorkingTreeChangesAsync(string repoPath, CancellationToken cancellationToken)
    {
        var status = await GitRunner.RunAsync(repoPath, ["status", "--porcelain", "--untracked-files=no"], cancellationToken: cancellationToken);
        return status.Succeeded && status.StdOut.Trim().Length > 0;
    }

    private static string DisplayName(string repoPath)
    {
        var name = Path.GetFileName(repoPath.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar));
        var clean = new string(name.Where(c => !char.IsControl(c)).ToArray());
        return clean.Length is > 0 and <= 200 ? clean : "local";
    }

    /// <summary>Runs the agent host and returns its exit code, or null when node could not be started.</summary>
    private static async Task<int?> RunAgentHostAsync(
        string hostMain,
        string workingDirectory,
        string inputPath,
        string outDir,
        string cloneDir,
        TextWriter stdout,
        TextWriter stderr,
        IReadOnlyDictionary<string, string?>? hostEnv,
        CancellationToken cancellationToken)
    {
        var info = new ProcessStartInfo("node")
        {
            WorkingDirectory = workingDirectory,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            RedirectStandardInput = true,
            UseShellExecute = false,
            CreateNoWindow = true,
        };
        info.ArgumentList.Add(hostMain);

        // Host mode: the agent host gets the parent environment (the owner's login and tools).
        info.Environment["NIGHTSHIFT_INPUT"] = inputPath;
        info.Environment["NIGHTSHIFT_OUTPUT"] = outDir;
        info.Environment["NIGHTSHIFT_WORKDIR"] = cloneDir;
        info.Environment["NIGHTSHIFT_MODE"] = "host";
        foreach (var (name, value) in hostEnv ?? new Dictionary<string, string?>())
        {
            if (value is null)
            {
                info.Environment.Remove(name);
            }
            else
            {
                info.Environment[name] = value;
            }
        }

        using var process = new Process { StartInfo = info };
        var gate = new object();
        process.OutputDataReceived += (_, e) =>
        {
            if (e.Data is not null)
            {
                lock (gate)
                {
                    stdout.WriteLine(e.Data);
                }
            }
        };
        process.ErrorDataReceived += (_, e) =>
        {
            if (e.Data is not null)
            {
                lock (gate)
                {
                    stderr.WriteLine(e.Data);
                }
            }
        };

        try
        {
            process.Start();
        }
        catch (Win32Exception)
        {
            await stderr.WriteLineAsync("error: node could not be started; install Node 24 or later and put it on PATH");
            return null;
        }

        process.StandardInput.Close();
        process.BeginOutputReadLine();
        process.BeginErrorReadLine();
        try
        {
            await process.WaitForExitAsync(cancellationToken);
        }
        catch (OperationCanceledException)
        {
            if (!process.HasExited)
            {
                process.Kill(entireProcessTree: true);
            }

            throw;
        }

        return process.ExitCode;
    }

    private static void CopyDirectory(string source, string destination)
    {
        Directory.CreateDirectory(destination);
        foreach (var file in Directory.EnumerateFiles(source, "*", SearchOption.AllDirectories))
        {
            var target = Path.Combine(destination, Path.GetRelativePath(source, file));
            Directory.CreateDirectory(Path.GetDirectoryName(target)!);
            File.Copy(file, target, overwrite: false);
        }
    }

    /// <summary>Deletes a directory tree, clearing the read-only flag git sets on object files (Windows).</summary>
    public static void DeleteDirectory(string path)
    {
        for (var attempt = 0; attempt < 3 && Directory.Exists(path); attempt++)
        {
            try
            {
                foreach (var file in Directory.EnumerateFiles(path, "*", SearchOption.AllDirectories))
                {
                    File.SetAttributes(file, FileAttributes.Normal);
                }

                Directory.Delete(path, recursive: true);
            }
            catch (IOException)
            {
                Thread.Sleep(200);
            }
            catch (UnauthorizedAccessException)
            {
                Thread.Sleep(200);
            }
        }
    }

    [GeneratedRegex("^[0-9a-f]{40}\\z")]
    private static partial Regex FullSha();

    [GeneratedRegex("^[A-Za-z0-9][A-Za-z0-9._/-]{0,200}\\z")]
    private static partial Regex PlainRef();
}
