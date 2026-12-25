using Nightshift.Core.Config;

namespace Nightshift.Dispatch.Tests.Config;

public sealed class PlatformConfigTests
{
    private const string Digest = "sha256:bdf57e528e45e4433820e045b29b4597825a1c9e38353532d90a01445013f82e";

    private const string Valid = $"""
        limits:
          global: 2
          per_repo: 1
          per_account: 1
        poller:
          cron: "*/5 * * * *"
          repos:
            - name: owner/app
              base: develop
              trust: owner
            - name: owner/other
        credentials:
          CLAUDE_CODE_OAUTH_TOKEN: env:CLAUDE_CODE_OAUTH_TOKEN
          NIGHTSHIFT_GITHUB_READ_TOKEN: file:/run/secrets/read
          NIGHTSHIFT_GITHUB_WRITE_TOKEN: user-secrets:write
          NIGHTSHIFT_GATE_KEY: env:NIGHTSHIFT_GATE_KEY
        workbenches:
          claude:
            agent: claude-code
            auth: subscription
            credentials: [CLAUDE_CODE_OAUTH_TOKEN]
            image: nightshift-workbench@{Digest}
            memory: 3GiB
            cpus: 2
            pids: 512
            workspace: 1GiB
            timeout: 20m
            internal: false
          smoke:
            agent: none
            image: busybox:1.37.0@{Digest}
            command: ["sh", "-c", "echo ok"]
            memory: 64MiB
            cpus: 0.5
            pids: 64
            workspace: 16MiB
            timeout: 336h
            internal: true
        """;

    private static IReadOnlyList<string> Problems(string yaml) =>
        Assert.Throws<PlatformConfigException>(() => PlatformConfig.Parse(yaml)).Problems;

    private static string Replace(string find, string with)
    {
        Assert.Contains(find, Valid, StringComparison.Ordinal);
        return Valid.Replace(find, with, StringComparison.Ordinal);
    }

    [Fact]
    public void AValidFileParsesWithItsDefaults()
    {
        var config = PlatformConfig.Parse(Valid);

        Assert.Equal(new LimitsConfig(2, 1, 1), config.Limits);
        Assert.Equal("*/5 * * * *", config.Poller.Cron);
        Assert.Equal(new PollerRepo("owner/app", "develop", "claude", RepoTrust.Owner), config.Poller.Repos[0]);
        Assert.Equal(new PollerRepo("owner/other", "main", "claude", RepoTrust.Sandbox), config.Poller.Repos[1]);
        var claude = config.Workbenches["claude"];
        Assert.Equal(3L * 1024 * 1024 * 1024, claude.MemoryBytes);
        Assert.Equal(TimeSpan.FromMinutes(20), claude.Timeout);
        Assert.Equal(["CLAUDE_CODE_OAUTH_TOKEN"], claude.Credentials);
        Assert.True(claude.Usable);
        Assert.Equal("CLAUDE_CODE_OAUTH_TOKEN", claude.Account);
        var smoke = config.Workbenches["smoke"];
        Assert.Equal(TimeSpan.FromHours(336), smoke.Timeout);
        Assert.Equal(0.5, smoke.Cpus);
        Assert.Equal(["sh", "-c", "echo ok"], smoke.Command);
        Assert.Equal("none:smoke", smoke.Account);
        Assert.Equal("file:/run/secrets/read", config.Credentials["NIGHTSHIFT_GITHUB_READ_TOKEN"]);
        Assert.Same(config.Poller.Repos[0], config.FindRepo("OWNER/App"));
    }

    [Fact]
    public void ThePlatformsOwnNightshiftYmlParses()
    {
        var path = FindUp("nightshift.yml");

        var config = PlatformConfig.Load(path);

        Assert.Equal(2, config.Limits.Global);
        Assert.Contains("claude", config.Workbenches); // usable or not: an owner pins their own local image here
        Assert.True(config.Workbenches["smoke"].Usable);
        Assert.Empty(config.Poller.Repos);
    }

    private const string EvalProfile = $"""
          eval:
            agent: none
            image: busybox:1.37.0@{Digest}
            command: ["judge"]
            network: none
            memory: 1GiB
            cpus: 1
            pids: 256
            workspace: 256MiB
            timeout: 10m
        """;

    [Fact]
    public void ANetworkNoneWorkbenchParsesAndImpliesInternal()
    {
        var config = PlatformConfig.Parse(Valid + "\n" + EvalProfile);

        var eval = config.Workbenches["eval"];
        Assert.True(eval.NoNetwork);
        Assert.True(eval.Internal);
        Assert.False(config.Workbenches["smoke"].NoNetwork);
        Assert.False(config.Workbenches["claude"].NoNetwork);
    }

    [Fact]
    public void ThePlatformsEvalWorkbenchHasNoNetworkAndRunsTheJudge()
    {
        var config = PlatformConfig.Load(FindUp("nightshift.yml"));

        var eval = config.Workbenches["eval"];
        Assert.True(eval.NoNetwork);
        Assert.Equal(["judge"], eval.Command);
        Assert.Equal(WorkbenchProfile.AgentNone, eval.Agent);
        Assert.Empty(eval.Credentials);
    }

    [Fact]
    public void NetworkMustBeNone()
    {
        var yaml = Valid + "\n" + EvalProfile.Replace("network: none", "network: host", StringComparison.Ordinal);

        Assert.Contains(Problems(yaml), p => p.Contains("network must be none", StringComparison.Ordinal));
    }

    [Fact]
    public void NetworkNoneContradictsInternalFalse()
    {
        var yaml = Valid + "\n" + EvalProfile.Replace("network: none", "network: none\n    internal: false", StringComparison.Ordinal);

        Assert.Contains(Problems(yaml), p => p.Contains("contradict", StringComparison.Ordinal));
    }

    [Fact]
    public void NetworkNoneIsRefusedForClaudeCode()
    {
        var yaml = Replace("internal: false", "network: none");

        Assert.Contains(Problems(yaml), p => p.Contains("cannot be used with claude-code", StringComparison.Ordinal));
    }

    [Fact]
    public void AllProblemsAreReportedTogether()
    {
        var yaml = """
            limits:
              global: 0
              per_repo: many
            wat: 1
            credentials:
              lower: env:X
              GOOD: not-a-reference
            workbenches:
              claude:
                agent: gpt
                memory: 3GB
                cpus: 0
                pids: 0
                workspace: 10
                timeout: soon
                bogus: true
            """;

        var problems = Problems(yaml);

        Assert.Contains(problems, p => p.Contains("unknown key \"wat\"", StringComparison.Ordinal));
        Assert.Contains(problems, p => p.Contains("limits.global", StringComparison.Ordinal));
        Assert.Contains(problems, p => p.Contains("limits.per_repo", StringComparison.Ordinal));
        Assert.Contains(problems, p => p.Contains("limits.per_account is required", StringComparison.Ordinal));
        Assert.Contains(problems, p => p.Contains("\"lower\" is not a valid name", StringComparison.Ordinal));
        Assert.Contains(problems, p => p.Contains("credentials.GOOD", StringComparison.Ordinal));
        Assert.Contains(problems, p => p.Contains("workbenches.claude.agent", StringComparison.Ordinal));
        Assert.Contains(problems, p => p.Contains("workbenches.claude.memory", StringComparison.Ordinal));
        Assert.Contains(problems, p => p.Contains("workbenches.claude.cpus", StringComparison.Ordinal));
        Assert.Contains(problems, p => p.Contains("workbenches.claude.pids", StringComparison.Ordinal));
        Assert.Contains(problems, p => p.Contains("workbenches.claude.timeout", StringComparison.Ordinal));
        Assert.Contains(problems, p => p.Contains("unknown key \"bogus\"", StringComparison.Ordinal));
        Assert.Contains(problems, p => p.Contains("workbenches.claude.image is required", StringComparison.Ordinal));
        Assert.True(problems.Count >= 12, string.Join("\n", problems));
    }

    [Theory]
    [InlineData("memory: 3GiB", "memory: 3GB")]
    [InlineData("memory: 3GiB", "memory: 3gib")]
    [InlineData("memory: 3GiB", "memory: 3072")]
    [InlineData("memory: 3GiB", "memory: 3 GiB")]
    [InlineData("memory: 3GiB", "memory: 0MiB")]
    [InlineData("workspace: 1GiB", "workspace: 1MB")]
    [InlineData("timeout: 20m", "timeout: 20")]
    [InlineData("timeout: 20m", "timeout: 1d")]
    [InlineData("timeout: 20m", "timeout: 0m")]
    [InlineData("timeout: 20m", "timeout: 20min")]
    public void SizesAndDurationsAreStrict(string find, string with)
    {
        var problems = Problems(Replace(find, with));
        Assert.Contains(problems, p => p.StartsWith("workbenches.claude.", StringComparison.Ordinal));
    }

    [Fact]
    public void KibMibGibAndSecondsMinutesHoursAreAccepted()
    {
        var config = PlatformConfig.Parse(Replace("memory: 3GiB", "memory: 3145728KiB").Replace("timeout: 20m", "timeout: 90s", StringComparison.Ordinal));
        Assert.Equal(3L * 1024 * 1024 * 1024, config.Workbenches["claude"].MemoryBytes);
        Assert.Equal(TimeSpan.FromSeconds(90), config.Workbenches["claude"].Timeout);
    }

    [Theory]
    [InlineData("NIGHTSHIFT_GITHUB_READ_TOKEN")]
    [InlineData("NIGHTSHIFT_GITHUB_WRITE_TOKEN")]
    [InlineData("NIGHTSHIFT_GATE_KEY")]
    [InlineData("NIGHTSHIFT_WEBHOOK_SECRET")]
    [InlineData("NIGHTSHIFT_DASHBOARD_TOKEN")]
    public void TheTrustedServicesCredentialsCanNeverGoToAWorkbench(string name)
    {
        var problems = Problems(Replace("credentials: [CLAUDE_CODE_OAUTH_TOKEN]", $"credentials: [CLAUDE_CODE_OAUTH_TOKEN, {name}]"));

        Assert.Contains(problems, p => p.Contains(name, StringComparison.Ordinal) && p.Contains("never passed to a workbench", StringComparison.Ordinal));
    }

    [Fact]
    public void ACredentialNameThatIsNotDefinedIsRefused()
    {
        var problems = Problems(Replace("credentials: [CLAUDE_CODE_OAUTH_TOKEN]", "credentials: [CLAUDE_CODE_OAUTH_TOKEN, MYSTERY]"));
        Assert.Contains(problems, p => p.Contains("MYSTERY is not defined under credentials", StringComparison.Ordinal));
    }

    [Fact]
    public void AnImageMustBePinnedByDigestUnlessItIsAPlaceholder()
    {
        var unpinned = Problems(Replace($"nightshift-workbench@{Digest}", "nightshift-workbench:latest"));
        Assert.Contains(unpinned, p => p.Contains("pinned by digest", StringComparison.Ordinal));

        var short_ = Problems(Replace($"nightshift-workbench@{Digest}", "nightshift-workbench@sha256:abc"));
        Assert.Contains(short_, p => p.Contains("pinned by digest", StringComparison.Ordinal));

        var placeholder = PlatformConfig.Parse(Replace($"nightshift-workbench@{Digest}", "nightshift-workbench@sha256:<pin after slice 4>"));
        Assert.False(placeholder.Workbenches["claude"].Usable);
        Assert.Contains("placeholder", placeholder.Workbenches["claude"].UnusableReason, StringComparison.Ordinal);
    }

    [Fact]
    public void AuthMustSuitTheAgent()
    {
        Assert.Contains(Problems(Replace("auth: subscription", "auth: api-key")), p => p.Contains("needs ANTHROPIC_API_KEY", StringComparison.Ordinal));
        Assert.Contains(Problems(Replace("    auth: subscription\n", string.Empty)), p => p.Contains("auth is required for claude-code", StringComparison.Ordinal));
        Assert.Contains(Problems(Replace("auth: subscription", "auth: host-login")), p => p.Contains("auth must be subscription or api-key", StringComparison.Ordinal));
        Assert.Contains(Problems(Replace("agent: none", "agent: none\n    auth: subscription")), p => p.Contains("does not apply to agent: none", StringComparison.Ordinal));
    }

    [Theory]
    [InlineData("claude-sonnet-5-5")]
    [InlineData("opus")]
    [InlineData("sonnet[1m]")]
    public void AWorkbenchCanNameItsModel(string model)
    {
        var config = PlatformConfig.Parse(Replace("auth: subscription", $"auth: subscription\n    model: {model}"));

        Assert.Equal(model, config.Workbenches["claude"].Model);
    }

    [Fact]
    public void WithoutAModelTheChoiceIsLeftToTheAgent()
    {
        Assert.Null(PlatformConfig.Parse(Valid).Workbenches["claude"].Model);
    }

    [Theory]
    [InlineData("\"\"")]
    [InlineData("--dangerously-skip-permissions")]
    [InlineData("claude sonnet")]
    [InlineData("\"sonnet\\n\"")]
    [InlineData("[sonnet, opus]")]
    public void AModelThatCouldNotBeANameIsRefused(string model)
    {
        var problems = Problems(Replace("auth: subscription", $"auth: subscription\n    model: {model}"));

        Assert.Contains(problems, p => p.StartsWith("workbenches.claude.model must be", StringComparison.Ordinal));
    }

    [Fact]
    public void AModelDoesNotApplyWhenNoAgentRuns()
    {
        var problems = Problems(Replace("agent: none", "agent: none\n    model: sonnet"));

        Assert.Contains(problems, p => p.Contains("workbenches.smoke.model does not apply to agent: none", StringComparison.Ordinal));
    }

    [Fact]
    public void ThePollerIsChecked()
    {
        Assert.Contains(Problems(Replace("- name: owner/other", "- name: owner/other\n      workbench: nope")), p => p.Contains("poller.repos[1].workbench", StringComparison.Ordinal));
        Assert.Contains(Problems(Replace("- name: owner/other", "- name: Owner/App")), p => p.Contains("listed twice", StringComparison.Ordinal));
        Assert.Contains(Problems(Replace("trust: owner", "trust: collaborators")), p => p.Contains("trust must be sandbox or owner", StringComparison.Ordinal));
        Assert.Contains(Problems(Replace("- name: owner/other", "- name: not-a-repo")), p => p.Contains("owner/name", StringComparison.Ordinal));
        Assert.Contains(Problems(Replace("cron: \"*/5 * * * *\"", "cron: soon")), p => p.Contains("poller.cron", StringComparison.Ordinal));
    }

    [Theory]
    [InlineData("")]
    [InlineData("- a\n- b")]
    [InlineData("limits: [")]
    [InlineData("limits:\n  global: 1\nlimits:\n  global: 2")]
    public void NonsenseIsReportedNotThrownAsAnotherException(string yaml)
    {
        Assert.NotEmpty(Problems(yaml));
    }

    [Fact]
    public void AMissingFileIsAProblemNotACrash()
    {
        var e = Assert.Throws<PlatformConfigException>(() => PlatformConfig.Load(Path.Combine(Path.GetTempPath(), "no-such-nightshift.yml")));
        Assert.Contains("could not read", e.Message, StringComparison.Ordinal);
    }

    private static string FindUp(string name)
    {
        for (var dir = new DirectoryInfo(AppContext.BaseDirectory); dir is not null; dir = dir.Parent)
        {
            var candidate = Path.Combine(dir.FullName, name);
            if (File.Exists(candidate))
            {
                return candidate;
            }
        }

        throw new FileNotFoundException(name);
    }
}
