using Nightshift.Core.Evals;
using Nightshift.Core.Git;

namespace Nightshift.Cli.Evals;

/// <summary>
/// Builds the git repo of an eval case from its plain files, the same way every time: one commit, a fixed author and date, no
/// hooks, no line-ending conversion, and the exec bit only on files that start with a shebang (the file system of the machine
/// that checked the case out has no say). The same case therefore gives the same base commit id on every machine, which the
/// tests pin.
/// </summary>
public static class CaseRepository
{
    public const string Branch = "main";
    public const string AuthorName = "Nightshift Eval";
    public const string AuthorEmail = "eval@nightshift.invalid";
    public const string CommitDate = "2026-01-01T00:00:00+00:00";
    public const string ReferenceBranch = "nightshift/reference";

    private const int PathsPerGitCall = 64;

    /// <summary>
    /// Copies <c>repo/</c> of the case into <paramref name="destination"/>, makes it a git repo and commits it.
    /// Returns the base commit id.
    /// </summary>
    /// <exception cref="EvalCaseException">The case's repo holds something a git tree cannot hold (a link).</exception>
    public static async Task<string> BuildAsync(EvalCase evalCase, string destination, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(evalCase);
        Directory.CreateDirectory(destination);
        var env = IsolatedGitEnv();
        var executable = new List<string>();

        foreach (var file in Directory.EnumerateFiles(evalCase.RepoPath, "*", SearchOption.AllDirectories).Order(StringComparer.Ordinal))
        {
            if (File.GetAttributes(file).HasFlag(FileAttributes.ReparsePoint))
            {
                throw new EvalCaseException($"repo holds a link ({Path.GetRelativePath(evalCase.RepoPath, file)}); a case repo must be plain files");
            }

            var relative = Path.GetRelativePath(evalCase.RepoPath, file);
            var target = Path.Combine(destination, relative);
            Directory.CreateDirectory(Path.GetDirectoryName(target)!);
            File.Copy(file, target, overwrite: false);
            if (StartsWithShebang(file))
            {
                executable.Add(relative.Replace('\\', '/'));
            }
        }

        await GitRunner.RunOrThrowAsync(destination, ["init", "-q", "-b", Branch, "--template="], env, cancellationToken);
        foreach (var setting in new[] { ("core.autocrlf", "false"), ("core.fileMode", "false"), ("core.safecrlf", "false"), ("commit.gpgsign", "false") })
        {
            await GitRunner.RunOrThrowAsync(destination, ["config", setting.Item1, setting.Item2], env, cancellationToken);
        }

        await GitRunner.RunOrThrowAsync(destination, ["add", "-A"], env, cancellationToken);
        foreach (var chunk in executable.Chunk(PathsPerGitCall))
        {
            await GitRunner.RunOrThrowAsync(destination, ["update-index", "--chmod=+x", "--", .. chunk], env, cancellationToken);
        }

        await GitRunner.RunOrThrowAsync(
            destination,
            ["commit", "-q", "--no-verify", "--no-gpg-sign", "-m", $"Base commit of eval case {evalCase.Id}"],
            WithIdentity(env),
            cancellationToken);
        return await GitRunner.RunOrThrowAsync(destination, ["rev-parse", "HEAD"], env, cancellationToken);
    }

    /// <summary>
    /// A bare clone of <paramref name="repo"/>: what the judge (and a sandboxed agent) gets as the base. Plain copy of objects, no
    /// hardlinks to the working repo.
    /// </summary>
    public static async Task CloneBareAsync(string repo, string destination, CancellationToken cancellationToken)
    {
        var env = IsolatedGitEnv();
        await GitRunner.RunOrThrowAsync(null, ["clone", "--quiet", "--bare", "--no-local", "--no-recurse-submodules", "--", repo, destination], env, cancellationToken);
    }

    /// <summary>
    /// Applies the case's reference patch on top of the base in a scratch clone, commits it (fixed identity) and bundles the one
    /// branch, the way the agent host bundles an agent's work. Returns the bundle's bytes and the number of commits.
    /// </summary>
    /// <exception cref="InvalidOperationException">The patch does not apply to the case's repo.</exception>
    public static async Task<byte[]> ReferenceBundleAsync(EvalCase evalCase, string repo, string baseSha, string scratch, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(evalCase);
        Directory.CreateDirectory(scratch);
        var env = IsolatedGitEnv();
        var work = Path.Combine(scratch, "reference-work");
        await GitRunner.RunOrThrowAsync(null, ["-c", "core.autocrlf=false", "clone", "--quiet", "--no-local", "--no-recurse-submodules", "--", repo, work], env, cancellationToken);
        await GitRunner.RunOrThrowAsync(work, ["config", "core.autocrlf", "false"], env, cancellationToken);
        await GitRunner.RunOrThrowAsync(work, ["checkout", "--quiet", "-b", ReferenceBranch, baseSha], env, cancellationToken);
        var applied = await GitRunner.RunAsync(work, ["apply", "--index", "--whitespace=nowarn", evalCase.ReferencePatchPath], env, cancellationToken);
        if (!applied.Succeeded)
        {
            throw new InvalidOperationException($"{EvalCase.ReferencePatchFileName} does not apply to the case's repo: {applied.StdErr.Trim()}");
        }

        await GitRunner.RunOrThrowAsync(
            work,
            ["commit", "-q", "--no-verify", "--no-gpg-sign", "-m", $"Reference solution of eval case {evalCase.Id}"],
            WithIdentity(env),
            cancellationToken);
        var bundle = Path.Combine(scratch, "reference.bundle");
        await GitRunner.RunOrThrowAsync(work, ["bundle", "create", bundle, $"refs/heads/{ReferenceBranch}", $"^{baseSha}"], env, cancellationToken);
        return await File.ReadAllBytesAsync(bundle, cancellationToken);
    }

    /// <summary>
    /// Environment that keeps the developer's own git config, attributes and templates out of every command. The empty files live in
    /// a folder of their own under the temp directory, never in a repo being built.
    /// </summary>
    public static Dictionary<string, string> IsolatedGitEnv()
    {
        var home = Path.Combine(Path.GetTempPath(), "nightshift-eval-gitenv");
        var xdg = Path.Combine(home, "xdg");
        Directory.CreateDirectory(xdg);
        var empty = Path.Combine(home, "empty-gitconfig");
        if (!File.Exists(empty))
        {
            File.WriteAllText(empty, string.Empty);
        }

        return new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["GIT_CONFIG_GLOBAL"] = empty,
            ["GIT_CONFIG_NOSYSTEM"] = "1",
            ["GIT_ATTR_NOSYSTEM"] = "1",
            ["XDG_CONFIG_HOME"] = xdg,
        };
    }

    private static Dictionary<string, string> WithIdentity(Dictionary<string, string> env) => new(env, StringComparer.Ordinal)
    {
        ["GIT_AUTHOR_NAME"] = AuthorName,
        ["GIT_AUTHOR_EMAIL"] = AuthorEmail,
        ["GIT_AUTHOR_DATE"] = CommitDate,
        ["GIT_COMMITTER_NAME"] = AuthorName,
        ["GIT_COMMITTER_EMAIL"] = AuthorEmail,
        ["GIT_COMMITTER_DATE"] = CommitDate,
    };

    private static bool StartsWithShebang(string file)
    {
        using var stream = File.OpenRead(file);
        var head = new byte[2];
        return stream.Read(head, 0, 2) == 2 && head[0] == (byte)'#' && head[1] == (byte)'!';
    }
}
