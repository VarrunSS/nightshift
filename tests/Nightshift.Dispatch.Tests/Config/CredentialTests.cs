using Nightshift.Core.Credentials;

namespace Nightshift.Dispatch.Tests.Config;

public sealed class CredentialTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), $"ns-cred-{Guid.NewGuid():N}");

    public CredentialTests()
    {
        Directory.CreateDirectory(_dir);
    }

    public void Dispose() => Directory.Delete(_dir, recursive: true);

    private static CredentialResolver Resolver(Dictionary<string, string>? env = null, Dictionary<string, string>? secrets = null) =>
        new(name => env?.GetValueOrDefault(name), secrets is null ? null : name => secrets.GetValueOrDefault(name));

    [Fact]
    public void EnvReferencesReadTheEnvironment()
    {
        Assert.Equal("sk-live-value", Resolver(new() { ["MY_TOKEN"] = "sk-live-value" }).Resolve("env:MY_TOKEN"));
    }

    [Fact]
    public void AMissingOrEmptyEnvVariableNamesTheReferenceButNoValue()
    {
        var e = Assert.Throws<CredentialException>(() => Resolver().Resolve("env:MY_TOKEN"));
        Assert.Contains("env:MY_TOKEN", e.Message, StringComparison.Ordinal);
        Assert.Throws<CredentialException>(() => Resolver(new() { ["MY_TOKEN"] = string.Empty }).Resolve("env:MY_TOKEN"));
    }

    [Theory]
    [InlineData("secret-value\n", "secret-value")]
    [InlineData("secret-value\r\n", "secret-value")]
    [InlineData("secret-value", "secret-value")]
    [InlineData("secret-value\n\n", "secret-value\n")]
    public void FileReferencesTrimOneTrailingNewline(string content, string expected)
    {
        var path = Path.Combine(_dir, "token");
        File.WriteAllText(path, content);

        Assert.Equal(expected, Resolver().Resolve($"file:{path}"));
    }

    [Fact]
    public void AFileOverSixtyFourKiBIsRefused()
    {
        var path = Path.Combine(_dir, "big");
        File.WriteAllText(path, new string('x', 64 * 1024 + 1));
        var e = Assert.Throws<CredentialException>(() => Resolver().Resolve($"file:{path}"));
        Assert.Contains("64 KiB", e.Message, StringComparison.Ordinal);

        var exact = Path.Combine(_dir, "exact");
        File.WriteAllText(exact, new string('x', 64 * 1024));
        Assert.Equal(64 * 1024, Resolver().Resolve($"file:{exact}").Length);
    }

    [Fact]
    public void AMissingFileIsAnError()
    {
        var e = Assert.Throws<CredentialException>(() => Resolver().Resolve($"file:{Path.Combine(_dir, "nope")}"));
        Assert.Contains("does not exist", e.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void UserSecretsReferencesUseTheStore()
    {
        Assert.Equal("dev-value", Resolver(secrets: new() { ["Github:Read"] = "dev-value" }).Resolve("user-secrets:Github:Read"));
        Assert.Throws<CredentialException>(() => Resolver(secrets: []).Resolve("user-secrets:Github:Read"));
        Assert.Throws<CredentialException>(() => Resolver().Resolve("user-secrets:Github:Read"));
    }

    [Theory]
    [InlineData("sk-ant-api03-REALSECRETVALUE")]
    [InlineData("vault:thing")]
    [InlineData("env:1BAD")]
    [InlineData("")]
    public void AnInvalidReferenceNeverEchoesItsText(string reference)
    {
        var e = Assert.Throws<CredentialException>(() => Resolver().Resolve(reference));
        if (reference.Length > 0)
        {
            Assert.DoesNotContain(reference, e.Message, StringComparison.Ordinal);
        }
    }

    [Fact]
    public void TheScrubberReplacesEveryResolvedValueOfEightCharactersOrMore()
    {
        var scrubber = new SecretScrubber(["abcdefgh12345", "short", "abcdefgh", "12345678"]);

        var text = scrubber.Scrub("token=abcdefgh12345 again abcdefgh12345, other 12345678 and short and abcdefgh");

        Assert.Equal("token=[redacted] again [redacted], other [redacted] and short and [redacted]", text);
    }

    [Fact]
    public void TheScrubberReplacesTheLongerSecretWhole()
    {
        var text = new SecretScrubber(["abcdefgh", "abcdefghIJKL"]).Scrub("x abcdefghIJKL y");
        Assert.Equal("x [redacted] y", text);
    }

    [Fact]
    public void AnEmptyScrubberChangesNothing()
    {
        Assert.Equal("hello", SecretScrubber.Empty.Scrub("hello"));
    }
}
