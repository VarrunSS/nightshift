using System.Formats.Tar;

namespace Nightshift.Sandbox.Docker;

/// <summary>
/// Builds the tar archives that are uploaded into a workbench's volumes (Docker's archive API, so no host path is ever
/// bind-mounted). Only regular files and directories go in: a link, device or socket in the Dispatcher's clone is
/// skipped, never followed. Everything is owned by the workbench user and is not group or world writable.
/// </summary>
public static class InputArchive
{
    public const int WorkbenchId = 20001;

    private const UnixFileMode PlainFileMode = UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.GroupRead | UnixFileMode.OtherRead;
    private const UnixFileMode ExecutableFileMode = PlainFileMode | UnixFileMode.UserExecute | UnixFileMode.GroupExecute | UnixFileMode.OtherExecute;
    private const UnixFileMode DirMode = UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute
        | UnixFileMode.GroupRead | UnixFileMode.GroupExecute | UnixFileMode.OtherRead | UnixFileMode.OtherExecute;

    /// <summary>
    /// The archive for the input volume: <c>input.json</c> and the bare clone under <c>repo.git/</c>.
    /// A <c>hooks</c> directory in the clone is left out: nothing executable from the outside is wanted in the workbench,
    /// and the agent host clones with an empty template.
    /// </summary>
    public static Task WriteInputAsync(Stream destination, ReadOnlyMemory<byte> inputJson, string bareRepoPath, CancellationToken cancellationToken) =>
        WriteInputAsync(destination, inputJson, bareRepoPath, null, cancellationToken);

    /// <summary>
    /// As above, plus <paramref name="extraFiles"/> (see <see cref="SandboxRequest.ExtraInputFiles"/>): regular files, owned by the workbench user
    /// and never executable, under directories made as needed. A bad path refuses the whole archive.
    /// </summary>
    /// <exception cref="SandboxException">An extra file has a path that is not allowed.</exception>
    public static async Task WriteInputAsync(
        Stream destination,
        ReadOnlyMemory<byte> inputJson,
        string bareRepoPath,
        IReadOnlyDictionary<string, byte[]>? extraFiles,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(destination);
        ArgumentNullException.ThrowIfNull(bareRepoPath);
        var extras = CheckExtraFiles(extraFiles);
        await using var writer = new TarWriter(destination, TarEntryFormat.Pax, leaveOpen: true);
        await writer.WriteEntryAsync(FileEntry("input.json", inputJson.ToArray(), PlainFileMode), cancellationToken);
        await writer.WriteEntryAsync(DirectoryEntry(RepoDirectory()), cancellationToken);
        await AddDirectoryAsync(writer, new DirectoryInfo(bareRepoPath), RepoDirectory(), isRoot: true, cancellationToken);
        var made = new HashSet<string>(StringComparer.Ordinal);
        foreach (var (path, content) in extras)
        {
            var segments = path.Split('/');
            for (var i = 1; i < segments.Length; i++)
            {
                var directory = string.Join('/', segments.Take(i));
                if (made.Add(directory))
                {
                    await writer.WriteEntryAsync(DirectoryEntry(directory), cancellationToken);
                }
            }

            await writer.WriteEntryAsync(FileEntry(path, content, PlainFileMode), cancellationToken);
        }
    }

    /// <summary>The most extra files, and the most bytes in them all, an input archive takes.</summary>
    public const int MaxExtraFiles = 512;

    public const long MaxExtraBytes = 64L * 1024 * 1024;

    private static List<KeyValuePair<string, byte[]>> CheckExtraFiles(IReadOnlyDictionary<string, byte[]>? files)
    {
        var list = new List<KeyValuePair<string, byte[]>>();
        if (files is null)
        {
            return list;
        }

        if (files.Count > MaxExtraFiles)
        {
            throw new SandboxException($"an input archive takes at most {MaxExtraFiles} extra files, not {files.Count}");
        }

        long total = 0;
        foreach (var file in files.OrderBy(f => f.Key, StringComparer.Ordinal))
        {
            var path = file.Key;
            var segments = path.Split('/');
            if (path.Length == 0
                || path.Length > 400
                || path.Contains('\\', StringComparison.Ordinal)
                || path.Contains('\0', StringComparison.Ordinal)
                || path.Any(char.IsControl)
                || segments.Any(s => s.Length == 0 || s is "." or "..")
                || (path.Length >= 2 && path[1] == ':'))
            {
                throw new SandboxException("an extra input file has a path that is not allowed (relative, forward slashes, no empty, . or .. segment)");
            }

            if (path == "input.json" || segments[0] == RepoDirectory())
            {
                throw new SandboxException($"an extra input file may not be named {path}: input.json and repo.git belong to the platform");
            }

            total += file.Value.LongLength;
            if (total > MaxExtraBytes)
            {
                throw new SandboxException($"the extra input files are larger than {MaxExtraBytes / (1024 * 1024)} MiB");
            }

            list.Add(file);
        }

        return list;
    }

    /// <summary>
    /// The archive for the output volume: one directory entry, <c>out</c>, owned by the workbench user, so the agent host can
    /// write there whatever the image holds at that path. It is uploaded at <c>/</c> of the loader: an entry named <c>.</c>
    /// in an upload to the volume's own path is skipped by Docker, but an upload at the parent chowns the mount point.
    /// </summary>
    public static async Task WriteOutputRootAsync(Stream destination, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(destination);
        await using var writer = new TarWriter(destination, TarEntryFormat.Pax, leaveOpen: true);
        await writer.WriteEntryAsync(DirectoryEntry("out"), cancellationToken);
    }

    private static string RepoDirectory() => WorkbenchContainer.RepoDirectoryName;

    private static async Task AddDirectoryAsync(TarWriter writer, DirectoryInfo directory, string entryPath, bool isRoot, CancellationToken cancellationToken)
    {
        foreach (var info in directory.EnumerateFileSystemInfos().OrderBy(i => i.Name, StringComparer.Ordinal))
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (info.Attributes.HasFlag(FileAttributes.ReparsePoint) || info.LinkTarget is not null)
            {
                continue;
            }

            var name = $"{entryPath}/{info.Name}";
            if (info is DirectoryInfo child)
            {
                if (isRoot && string.Equals(info.Name, "hooks", StringComparison.Ordinal))
                {
                    continue;
                }

                await writer.WriteEntryAsync(DirectoryEntry(name), cancellationToken);
                await AddDirectoryAsync(writer, child, name, isRoot: false, cancellationToken);
            }
            else if (info is FileInfo file)
            {
                var mode = !OperatingSystem.IsWindows() && file.UnixFileMode.HasFlag(UnixFileMode.UserExecute) ? ExecutableFileMode : PlainFileMode;
                var entry = new PaxTarEntry(TarEntryType.RegularFile, name)
                {
                    Mode = mode,
                    Uid = WorkbenchId,
                    Gid = WorkbenchId,
                    ModificationTime = file.LastWriteTimeUtc,
                    DataStream = new FileStream(file.FullName, System.IO.FileMode.Open, FileAccess.Read, FileShare.Read, 81920, useAsync: true),
                };
                try
                {
                    await writer.WriteEntryAsync(entry, cancellationToken);
                }
                finally
                {
                    await entry.DataStream.DisposeAsync();
                }
            }
        }
    }

    private static PaxTarEntry FileEntry(string name, byte[] content, UnixFileMode mode) => new(TarEntryType.RegularFile, name)
    {
        Mode = mode,
        Uid = WorkbenchId,
        Gid = WorkbenchId,
        ModificationTime = DateTimeOffset.UtcNow,
        DataStream = new MemoryStream(content, writable: false),
    };

    private static PaxTarEntry DirectoryEntry(string name) => new(TarEntryType.Directory, name)
    {
        Mode = DirMode,
        Uid = WorkbenchId,
        Gid = WorkbenchId,
        ModificationTime = DateTimeOffset.UtcNow,
    };
}
