using System.Diagnostics;

namespace Nightshift.Dispatch.Tests;

/// <summary>Whether a Docker daemon answers. Checked once per test run.</summary>
public static class DockerAvailability
{
    private static readonly Lazy<string?> Problem = new(Probe);

    public static bool IsAvailable => Problem.Value is null;

    public static string Reason => Problem.Value ?? string.Empty;

    private static string? Probe()
    {
        try
        {
            var info = new ProcessStartInfo("docker", ["info", "--format", "{{.ServerVersion}}"])
            {
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false,
                CreateNoWindow = true,
            };
            using var process = Process.Start(info);
            if (process is null)
            {
                return "docker could not be started";
            }

            var output = process.StandardOutput.ReadToEndAsync();
            var error = process.StandardError.ReadToEndAsync();
            if (!process.WaitForExit(20_000))
            {
                process.Kill(entireProcessTree: true);
                return "docker did not answer within 20 seconds";
            }

            return process.ExitCode == 0 && output.Result.Trim().Length > 0
                ? null
                : $"the Docker daemon is not reachable ({error.Result.Trim().Split('\n')[0]})";
        }
        catch (System.ComponentModel.Win32Exception)
        {
            return "docker is not installed or not on PATH";
        }
    }
}

/// <summary>A fact that needs a Docker daemon (Testcontainers). Skipped, with a reason, when there is none.</summary>
[AttributeUsage(AttributeTargets.Method)]
public sealed class DockerFactAttribute : FactAttribute
{
    public DockerFactAttribute()
    {
        if (!DockerAvailability.IsAvailable)
        {
            Skip = $"needs Docker, skipped: {DockerAvailability.Reason}";
        }
    }
}

/// <summary>A theory that needs a Docker daemon. Skipped, with a reason, when there is none.</summary>
[AttributeUsage(AttributeTargets.Method)]
public sealed class DockerTheoryAttribute : TheoryAttribute
{
    public DockerTheoryAttribute()
    {
        if (!DockerAvailability.IsAvailable)
        {
            Skip = $"needs Docker, skipped: {DockerAvailability.Reason}";
        }
    }
}
