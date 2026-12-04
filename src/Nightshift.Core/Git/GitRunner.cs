using System.Diagnostics;
using System.Text;

namespace Nightshift.Core.Git;

/// <summary>The outcome of one git invocation. A non-zero exit is a result, not an exception.</summary>
public sealed record GitResult(int ExitCode, string StdOut, string StdErr)
{
    public bool Succeeded => ExitCode == 0;
}

/// <summary>Runs the git command line with prompts and the system config switched off.</summary>
public static class GitRunner
{
    /// <summary>
    /// Runs <c>git</c> with the given arguments. Credentials are never prompted for
    /// (<c>GIT_TERMINAL_PROMPT=0</c>) and the system-wide config is ignored (<c>GIT_CONFIG_NOSYSTEM=1</c>).
    /// <paramref name="env"/> adds or overrides variables on top of the parent environment.
    /// </summary>
    public static async Task<GitResult> RunAsync(
        string? workDir,
        IEnumerable<string> args,
        IReadOnlyDictionary<string, string>? env = null,
        CancellationToken cancellationToken = default)
    {
        var info = new ProcessStartInfo("git")
        {
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            RedirectStandardInput = true,
            UseShellExecute = false,
            CreateNoWindow = true,
            StandardOutputEncoding = Encoding.UTF8,
            StandardErrorEncoding = Encoding.UTF8,
        };
        if (workDir is not null)
        {
            info.WorkingDirectory = workDir;
        }

        foreach (var arg in args)
        {
            info.ArgumentList.Add(arg);
        }

        info.Environment["GIT_TERMINAL_PROMPT"] = "0";
        info.Environment["GIT_CONFIG_NOSYSTEM"] = "1";
        if (env is not null)
        {
            foreach (var (name, value) in env)
            {
                info.Environment[name] = value;
            }
        }

        using var process = new Process { StartInfo = info };
        try
        {
            process.Start();
        }
        catch (System.ComponentModel.Win32Exception e)
        {
            throw new InvalidOperationException("git could not be started; is it installed and on PATH?", e);
        }

        process.StandardInput.Close();
        var stdout = process.StandardOutput.ReadToEndAsync(cancellationToken);
        var stderr = process.StandardError.ReadToEndAsync(cancellationToken);
        try
        {
            await process.WaitForExitAsync(cancellationToken);
            return new GitResult(process.ExitCode, await stdout, await stderr);
        }
        catch (OperationCanceledException)
        {
            if (!process.HasExited)
            {
                process.Kill(entireProcessTree: true);
            }

            throw;
        }
    }

    /// <summary>Runs git and returns trimmed stdout, or throws with git's own message.</summary>
    public static async Task<string> RunOrThrowAsync(
        string? workDir,
        IEnumerable<string> args,
        IReadOnlyDictionary<string, string>? env = null,
        CancellationToken cancellationToken = default)
    {
        var argList = args.ToList();
        var result = await RunAsync(workDir, argList, env, cancellationToken);
        if (!result.Succeeded)
        {
            var message = string.IsNullOrWhiteSpace(result.StdErr) ? result.StdOut : result.StdErr;
            throw new InvalidOperationException($"git {string.Join(' ', argList.Take(2))} failed: {message.Trim()}");
        }

        return result.StdOut.Trim();
    }

    /// <summary>True when a <c>git</c> executable runs.</summary>
    public static bool IsAvailable()
    {
        try
        {
            return RunAsync(null, ["--version"]).GetAwaiter().GetResult().Succeeded;
        }
        catch (InvalidOperationException)
        {
            return false;
        }
    }
}
