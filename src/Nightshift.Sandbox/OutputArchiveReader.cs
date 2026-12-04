using System.Formats.Tar;

namespace Nightshift.Sandbox;

/// <summary>The archive was refused as a whole: it holds a link, a device, a FIFO or an unsafe path.</summary>
public sealed class OutputArchiveException : Exception
{
    public OutputArchiveException()
    {
    }

    public OutputArchiveException(string message)
        : base(message)
    {
    }

    public OutputArchiveException(string message, Exception innerException)
        : base(message, innerException)
    {
    }
}

/// <summary>What was kept from an output archive.</summary>
public sealed record OutputArchive(IReadOnlyDictionary<string, byte[]> Files, IReadOnlyList<string> Truncated);

/// <summary>
/// Reads the tar a workbench's output directory comes back as (Docker's archive API) and keeps only
/// regular files with the allowed names (see SandboxFiles), within their size caps. The stream is untrusted
/// (ADR 0003): a symlink, hardlink, device, FIFO or path traversal anywhere in it refuses the whole
/// archive, and other regular files are skipped unread.
/// </summary>
public static class OutputArchiveReader
{
    /// <summary>The most bytes read from the stream in all, whatever the entries claim.</summary>
    public const long MaxArchiveBytes = 512L * 1024 * 1024;

    /// <param name="tar">The archive stream.</param>
    /// <param name="rootDirectory">
    /// The directory the files sit in when the archive was made from a directory (<c>docker cp c:/out -</c>
    /// yields <c>out/result.json</c>). Files may be at the top or directly under it.
    /// </param>
    /// <param name="cancellationToken">Cancels the read.</param>
    /// <exception cref="OutputArchiveException">The archive is unsafe or malformed.</exception>
    public static async Task<OutputArchive> ReadAsync(Stream tar, string? rootDirectory = null, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(tar);
        var files = new Dictionary<string, byte[]>(StringComparer.Ordinal);
        var truncated = new List<string>();
        await using var limited = new LimitedStream(tar, MaxArchiveBytes);
        try
        {
            await using var reader = new TarReader(limited, leaveOpen: true);
            while (await reader.GetNextEntryAsync(copyData: false, cancellationToken) is { } entry)
            {
                switch (entry.EntryType)
                {
                    case TarEntryType.RegularFile or TarEntryType.V7RegularFile or TarEntryType.ContiguousFile:
                        CheckPath(entry.Name);
                        var allowed = AllowedName(entry.Name, rootDirectory);
                        if (allowed is not null)
                        {
                            await KeepAsync(entry, allowed, files, truncated, cancellationToken);
                        }

                        break;
                    case TarEntryType.Directory:
                        CheckPath(entry.Name);
                        break;
                    case TarEntryType.GlobalExtendedAttributes or TarEntryType.ExtendedAttributes:
                        break;
                    default:
                        throw new OutputArchiveException(
                            $"the output archive holds a {entry.EntryType} entry, which is not allowed (only regular files and directories)");
                }
            }
        }
        catch (InvalidDataException e)
        {
            throw new OutputArchiveException("the output archive is not a valid tar", e);
        }
        catch (EndOfStreamException e)
        {
            throw new OutputArchiveException("the output archive ended early", e);
        }

        return new OutputArchive(files, truncated);
    }

    private static async Task KeepAsync(
        TarEntry entry,
        string name,
        Dictionary<string, byte[]> files,
        List<string> truncated,
        CancellationToken cancellationToken)
    {
        if (files.ContainsKey(name) || truncated.Contains(name))
        {
            throw new OutputArchiveException($"the output archive holds {name} more than once");
        }

        var cap = SandboxFiles.Limits[name];
        var length = entry.Length;
        if (length > cap)
        {
            truncated.Add(name);
            if (name != SandboxFiles.TranscriptJsonl)
            {
                // A cut-off bundle, patch or result is worse than none: leave it out.
                return;
            }
        }

        var take = (int)Math.Min(length, cap);
        var buffer = new byte[take];
        if (take > 0 && entry.DataStream is { } data)
        {
            await data.ReadExactlyAsync(buffer, cancellationToken);
        }

        files[name] = buffer;
    }

    private static string? AllowedName(string entryName, string? rootDirectory)
    {
        var name = Normalise(entryName);
        if (rootDirectory is not null)
        {
            var prefix = Normalise(rootDirectory) + "/";
            if (name.StartsWith(prefix, StringComparison.Ordinal))
            {
                name = name[prefix.Length..];
            }
        }

        return SandboxFiles.Limits.ContainsKey(name) ? name : null;
    }

    private static string Normalise(string name)
    {
        while (name.StartsWith("./", StringComparison.Ordinal))
        {
            name = name[2..];
        }

        return name.TrimEnd('/');
    }

    private static void CheckPath(string name)
    {
        if (name.Length == 0
            || name.Contains('\0', StringComparison.Ordinal)
            || name.Contains('\\', StringComparison.Ordinal)
            || name.StartsWith('/')
            || (name.Length >= 2 && name[1] == ':' && char.IsAsciiLetter(name[0]))
            || name.Split('/').Contains(".."))
        {
            throw new OutputArchiveException("the output archive holds an unsafe path");
        }
    }

    /// <summary>Reads at most a set number of bytes, then fails, so a hostile stream cannot make the Dispatcher read forever.</summary>
    private sealed class LimitedStream(Stream inner, long limit) : Stream
    {
        private long _remaining = limit;

        public override bool CanRead => true;

        public override bool CanSeek => false;

        public override bool CanWrite => false;

        public override long Length => throw new NotSupportedException();

        public override long Position
        {
            get => throw new NotSupportedException();
            set => throw new NotSupportedException();
        }

        public override void Flush()
        {
        }

        public override int Read(byte[] buffer, int offset, int count) => Read(buffer.AsSpan(offset, count));

        public override int Read(Span<byte> buffer)
        {
            var read = inner.Read(buffer[..(int)Math.Min(buffer.Length, Math.Max(_remaining, 0) + 1)]);
            return Account(read);
        }

        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            var read = await inner.ReadAsync(buffer[..(int)Math.Min(buffer.Length, Math.Max(_remaining, 0) + 1)], cancellationToken);
            return Account(read);
        }

        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();

        public override void SetLength(long value) => throw new NotSupportedException();

        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();

        private int Account(int read)
        {
            _remaining -= read;
            if (_remaining < 0)
            {
                throw new OutputArchiveException($"the output archive is larger than {MaxArchiveBytes / (1024 * 1024)} MiB");
            }

            return read;
        }
    }
}
