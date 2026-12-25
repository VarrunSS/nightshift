using System.Text.RegularExpressions;

namespace Nightshift.Tests.Deploy;

/// <summary>Static checks on the Dockerfiles in images/: no Docker needed, so they also run in `test-short`.</summary>
public sealed partial class ImageFileTests
{
    private static readonly string[] Images = ["gatekeeper", "dispatcher", "api"];

    private static string RepoRoot()
    {
        for (var dir = new DirectoryInfo(AppContext.BaseDirectory); dir is not null; dir = dir.Parent)
        {
            if (File.Exists(Path.Combine(dir.FullName, "Nightshift.slnx")))
            {
                return dir.FullName;
            }
        }

        throw new InvalidOperationException("Nightshift.slnx was not found above the test binaries");
    }

    private static string Dockerfile(string image) => File.ReadAllText(Path.Combine(RepoRoot(), "images", image, "Dockerfile"));

    private static IEnumerable<string> Code(string image) =>
        Dockerfile(image).Split('\n').Select(line => line.TrimEnd('\r')).Where(line => !line.TrimStart().StartsWith('#'));

    [Theory]
    [InlineData("gatekeeper")]
    [InlineData("dispatcher")]
    [InlineData("api")]
    public void EveryBaseImageIsPinnedByAnArgDigestAndTheRuntimeRunsAsANumericNonRootUser(string image)
    {
        var text = Dockerfile(image);
        var code = Code(image).ToList();

        foreach (var from in code.Where(l => l.StartsWith("FROM ", StringComparison.Ordinal)))
        {
            // FROM <image> or FROM <earlier stage>. An image must be written as ${IMAGE}@${DIGEST}.
            Assert.Matches(PinnedOrStage(), from);
        }

        foreach (var digest in Regex.Matches(text, @"^ARG \w+_DIGEST=(\S+)", RegexOptions.Multiline | RegexOptions.CultureInvariant).Select(m => m.Groups[1].Value))
        {
            Assert.Matches(Sha256(), digest);
        }

        var user = Assert.Single(code, l => l.StartsWith("USER ", StringComparison.Ordinal));
        Assert.Matches(NumericUser(), user);
        Assert.NotEqual("USER 0:0", user);
        Assert.Equal(user, code.Last(l => l.StartsWith("USER ", StringComparison.Ordinal)));
        Assert.Contains("dotnet publish", text, StringComparison.Ordinal);
        Assert.Contains("-c Release", text, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("gatekeeper")]
    [InlineData("dispatcher")]
    [InlineData("api")]
    public void TheRuntimeImageHasNoSdkAndNoDockerCli(string image)
    {
        var finalStage = Dockerfile(image)[Dockerfile(image).LastIndexOf("AS final", StringComparison.Ordinal)..];
        var runtimeFrom = Code(image).Last(l => l.StartsWith("FROM ", StringComparison.Ordinal));

        Assert.DoesNotContain("dotnet/sdk", runtimeFrom, StringComparison.Ordinal);
        Assert.DoesNotContain("docker.io", finalStage, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotMatch(DockerCliInstall(), finalStage);
    }

    /// <summary>Without the setting the Api starts healthy but answers 404 for every page, although the image holds them.</summary>
    [Fact]
    public void TheApiIsToldWhichFolderItsDashboardWasCopiedTo()
    {
        var copy = Assert.Single(Code("api"), l => l.StartsWith("COPY --from=dashboard ", StringComparison.Ordinal));
        var folder = copy.Split(' ', StringSplitOptions.RemoveEmptyEntries)[^1];

        Assert.Contains(Code("api"), l => l.TrimEnd('\\').Trim().EndsWith($"Api__DashboardDir={folder}", StringComparison.Ordinal));
    }

    [Fact]
    public void OnlyTheGatekeeperCarriesGitleaksAndItIsPinnedByVersionAndChecksum()
    {
        var gatekeeper = Dockerfile("gatekeeper");

        Assert.Matches(new Regex(@"^ARG GITLEAKS_VERSION=8\.\d+\.\d+$", RegexOptions.Multiline | RegexOptions.CultureInvariant, TimeSpan.FromSeconds(2)), gatekeeper);
        Assert.Equal(2, Regex.Count(gatekeeper, @"^ARG GITLEAKS_SHA256_\w+=[0-9a-f]{64}\r?$", RegexOptions.Multiline | RegexOptions.CultureInvariant));
        Assert.Equal(2, Regex.Count(gatekeeper, @"ADD --checksum=sha256:\$\{GITLEAKS_SHA256_\w+\}", RegexOptions.CultureInvariant));
        Assert.Contains("https://github.com/gitleaks/gitleaks/releases/download/", gatekeeper, StringComparison.Ordinal);
        Assert.Contains("gitleaks.toml", File.ReadAllText(Path.Combine(RepoRoot(), "src", "Nightshift.Gatekeeper", "Nightshift.Gatekeeper.csproj")), StringComparison.Ordinal);
        Assert.DoesNotContain("gitleaks", Dockerfile("dispatcher"), StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("gitleaks", Dockerfile("api"), StringComparison.OrdinalIgnoreCase);

        // The image's pinned version and the version the service insists on at start-up are the same one.
        var pinned = Regex.Match(gatekeeper, @"^ARG GITLEAKS_VERSION=(\S+)", RegexOptions.Multiline | RegexOptions.CultureInvariant).Groups[1].Value.Trim();
        Assert.Equal(pinned, new Nightshift.Gatekeeper.GatekeeperOptions().MinGitleaksVersion);
    }

    [Fact]
    public void OnlyTheDispatcherAndTheGatekeeperHaveGit()
    {
        Assert.Contains("install -y --no-install-recommends git", Dockerfile("gatekeeper"), StringComparison.Ordinal);
        Assert.Contains("install -y --no-install-recommends git", Dockerfile("dispatcher"), StringComparison.Ordinal);
        Assert.DoesNotContain("git", string.Join('\n', Code("api")).Replace("github", string.Empty, StringComparison.OrdinalIgnoreCase), StringComparison.OrdinalIgnoreCase);
    }

    [Theory]
    [InlineData("gatekeeper")]
    [InlineData("dispatcher")]
    [InlineData("api")]
    public void TheBuildContextExcludesEnvFilesAndEverythingButSource(string image)
    {
        var ignore = File.ReadAllLines(Path.Combine(RepoRoot(), "images", image, "Dockerfile.dockerignore")).Select(l => l.Trim()).ToList();

        Assert.Equal("*", ignore.First(l => l.Length > 0 && !l.StartsWith('#')));
        Assert.DoesNotContain(ignore, l => l.StartsWith("!.env", StringComparison.Ordinal));
        Assert.Contains("!src", ignore);
        Assert.Contains("**/bin", ignore);
        Assert.Contains("**/obj", ignore);
    }

    [GeneratedRegex(@"^FROM (\$\{\w+\}@\$\{\w+_DIGEST\}|[\w-]+(\$\{\w+\})?)( AS [\w-]+)?\z", RegexOptions.CultureInvariant)]
    private static partial Regex PinnedOrStage();

    [GeneratedRegex(@"^sha256:[0-9a-f]{64}\z", RegexOptions.CultureInvariant)]
    private static partial Regex Sha256();

    [GeneratedRegex(@"^USER [1-9][0-9]*:[1-9][0-9]*\z", RegexOptions.CultureInvariant)]
    private static partial Regex NumericUser();

    [GeneratedRegex(@"(docker-ce-cli|docker\.io|docker-cli|download\.docker\.com)", RegexOptions.CultureInvariant | RegexOptions.IgnoreCase)]
    private static partial Regex DockerCliInstall();
}
