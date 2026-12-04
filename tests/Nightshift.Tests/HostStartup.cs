namespace Nightshift.Tests;

/// <summary>
/// Reads why a WebApplicationFactory host would not start. When startup throws, <c>app.Run()</c> disposes the host while the
/// factory may still be using it, so under load the factory can surface an <see cref="ObjectDisposedException"/> in place of
/// the startup error. A real startup error never contains one, so only that race is retried, each time with a fresh factory.
/// </summary>
internal static class HostStartup
{
    public static string Failure(Func<HttpClient> start)
    {
        var text = string.Empty;
        for (var attempt = 0; attempt < 5; attempt++)
        {
            var failure = Record.Exception(() => start().Dispose());
            Assert.NotNull(failure);
            text = ChainText(failure) + failure;
            if (!IsDisposalRace(failure))
            {
                return text;
            }
        }

        return text;
    }

    private static bool IsDisposalRace(Exception? e)
    {
        for (; e is not null; e = e.InnerException)
        {
            if (e is ObjectDisposedException)
            {
                return true;
            }
        }

        return false;
    }

    private static string ChainText(Exception? e)
    {
        var text = new System.Text.StringBuilder();
        for (; e is not null; e = e.InnerException)
        {
            text.AppendLine(e.Message);
        }

        return text.ToString();
    }
}
