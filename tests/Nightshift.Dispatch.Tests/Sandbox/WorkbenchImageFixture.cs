using System.Diagnostics;

namespace Nightshift.Dispatch.Tests.Sandbox;

/// <summary>A fact that needs Docker and Node (to compile the agent host). Skipped, with a reason, without them.</summary>
[AttributeUsage(AttributeTargets.Method)]
public sealed class DockerWorkbenchFactAttribute : FactAttribute
{
    public DockerWorkbenchFactAttribute()
    {
        if (!DockerAvailability.IsAvailable)
        {
            Skip = $"needs Docker, skipped: {DockerAvailability.Reason}";
        }
        else if (!WorkbenchImageFixture.NodeAvailable)
        {
            Skip = "needs node on PATH to compile the agent host, skipped";
        }
    }
}

/// <summary>
/// Builds the real workbench image (the agent host is compiled, then images/workbench/Dockerfile is built, which is what
/// images/workbench/build.sh does; the script is not called because <c>bash</c> on a Windows PATH may be WSL's, which cannot
/// drive Docker the same way; cached layers make a rebuild quick), then a test-only layer on top of it that points the agent
/// host at the fake-claude fixture. The fake variant is what the end-to-end test runs; its reference is
/// <c>name@sha256:&lt;local image id&gt;</c>, which passes the hardening floor's digest rule.
/// </summary>
public sealed class WorkbenchImageFixture : IAsyncLifetime
{
    private const string RealTag = "nightshift-workbench:test";
    private const string FakeTag = "nightshift-workbench-fake:test";

    private string? _contextDir;

    public static bool NodeAvailable { get; } = ProbeNode();

    /// <summary>The real workbench image, as nightshift-workbench@sha256:&lt;id&gt;.</summary>
    public string RealImage { get; private set; } = string.Empty;

    /// <summary>The real image plus the fake agent, as nightshift-workbench-fake@sha256:&lt;id&gt;.</summary>
    public string FakeImage { get; private set; } = string.Empty;

    public async Task InitializeAsync()
    {
        if (!DockerAvailability.IsAvailable || !NodeAvailable)
        {
            return;
        }

        var root = SandboxTestSupport.RepoRoot();
        var tsc = Path.Combine(root, "agent-host", "node_modules", "typescript", "lib", "tsc.js");
        if (!File.Exists(tsc))
        {
            throw new InvalidOperationException("agent-host/node_modules is missing; run the setup task first");
        }

        var (compiled, compileOut, compileErr) = await RunAsync("node", [tsc, "-p", Path.Combine(root, "agent-host", "tsconfig.json")], root);
        if (compiled != 0)
        {
            throw new InvalidOperationException($"compiling the agent host failed (exit {compiled}):\n{compileOut}{compileErr}");
        }

        var (code, _, log) = await RunAsync("docker", ["build", "-f", "images/workbench/Dockerfile", "-t", RealTag, "."], root);
        if (code != 0)
        {
            throw new InvalidOperationException($"docker build of the workbench image failed (exit {code}):\n{log}");
        }

        var (_, realId, _) = await RunAsync("docker", ["image", "inspect", "--format", "{{.Id}}", RealTag], root);
        RealImage = "nightshift-workbench@" + realId.Trim();

        _contextDir = Path.Combine(Path.GetTempPath(), "nightshift-fake-agent-" + Guid.NewGuid().ToString("N")[..8]);
        Directory.CreateDirectory(_contextDir);
        File.Copy(Path.Combine(root, "agent-host", "test", "fixtures", "fake-claude.mjs"), Path.Combine(_contextDir, "fake-claude.mjs"));
        await File.WriteAllTextAsync(
            Path.Combine(_contextDir, "Dockerfile"),
            """
            FROM nightshift-workbench:test
            USER root
            COPY --chmod=0644 fake-claude.mjs /opt/nightshift-test/fake-claude.mjs
            RUN chmod 0755 /opt/nightshift-test
            USER 20001:20001
            # The agent host runs the fake CLI through the adapter's seam; nothing here talks to a model.
            ENV NIGHTSHIFT_CLAUDE_BIN=node \
                NIGHTSHIFT_CLAUDE_ARGS_PREFIX=/opt/nightshift-test/fake-claude.mjs \
                FAKE_MODE=fix-on-feedback \
                FAKE_PRINT_ENV=CLAUDE_CODE_OAUTH_TOKEN
            """);
        var (built, _, buildLog) = await RunAsync("docker", ["build", "-t", FakeTag, "."], _contextDir);
        if (built != 0)
        {
            throw new InvalidOperationException($"building the fake-agent layer failed (exit {built}):\n{buildLog}");
        }

        var (_, id, _) = await RunAsync("docker", ["image", "inspect", "--format", "{{.Id}}", FakeTag], _contextDir);
        FakeImage = "nightshift-workbench-fake@" + id.Trim();
    }

    public Task DisposeAsync()
    {
        if (_contextDir is not null)
        {
            Directory.Delete(_contextDir, recursive: true);
        }

        return Task.CompletedTask;
    }

    private static bool ProbeNode()
    {
        try
        {
            using var process = Process.Start(new ProcessStartInfo("node", ["--version"]) { RedirectStandardOutput = true, RedirectStandardError = true, UseShellExecute = false, CreateNoWindow = true });
            return process is not null && process.WaitForExit(15_000) && process.ExitCode == 0;
        }
        catch (System.ComponentModel.Win32Exception)
        {
            return false;
        }
    }

    private static async Task<(int Code, string Output, string Log)> RunAsync(string file, IReadOnlyList<string> args, string workingDirectory)
    {
        var info = new ProcessStartInfo(file, args)
        {
            WorkingDirectory = workingDirectory,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true,
        };
        using var process = Process.Start(info) ?? throw new InvalidOperationException($"{file} could not be started");
        var stdout = process.StandardOutput.ReadToEndAsync();
        var stderr = process.StandardError.ReadToEndAsync();
        await process.WaitForExitAsync();
        return (process.ExitCode, await stdout, await stderr);
    }
}
