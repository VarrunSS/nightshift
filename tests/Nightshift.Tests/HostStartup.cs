namespace Nightshift.Tests;

/// <summary>Reads why a host would not start. Use it with a <see cref="StartupOrderedFactory{TEntryPoint}"/>, or the reason can be lost.</summary>
internal static class HostStartup
{
    public static string Failure(Func<HttpClient> start)
    {
        var failure = Record.Exception(() => start().Dispose());
        Assert.NotNull(failure);
        return failure.ToString();
    }
}
