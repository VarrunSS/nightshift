using System.Formats.Tar;
using System.Text;
using Nightshift.Sandbox;

namespace Nightshift.Dispatch.Tests.Sandbox;

public sealed class OutputArchiveReaderTests
{
    private static MemoryStream Tar(Action<TarWriter> fill, TarEntryFormat format = TarEntryFormat.Pax)
    {
        var stream = new MemoryStream();
        using (var writer = new TarWriter(stream, format, leaveOpen: true))
        {
            fill(writer);
        }

        stream.Position = 0;
        return stream;
    }

    private static void File(TarWriter writer, string name, byte[] content)
    {
        var entry = new PaxTarEntry(TarEntryType.RegularFile, name) { DataStream = new MemoryStream(content) };
        writer.WriteEntry(entry);
    }

    private static void File(TarWriter writer, string name, string content) => File(writer, name, Encoding.UTF8.GetBytes(content));

    private static async Task<OutputArchiveException> RefusedAsync(MemoryStream tar, string? root = null) =>
        await Assert.ThrowsAsync<OutputArchiveException>(() => OutputArchiveReader.ReadAsync(tar, root));

    [Fact]
    public async Task OnlyTheFourAllowedFilesAreKept()
    {
        using var tar = Tar(w =>
        {
            File(w, "result.json", "{}");
            File(w, "shift.bundle", "BUNDLE");
            File(w, "transcript.jsonl", "{\"a\":1}\n");
            File(w, "changes.patch", "diff");
            File(w, "notes.txt", "ignored");
            File(w, "sub/result.json", "ignored: nested");
            File(w, "Result.json", "ignored: wrong case");
        });

        var archive = await OutputArchiveReader.ReadAsync(tar);

        Assert.Equal(["changes.patch", "result.json", "shift.bundle", "transcript.jsonl"], archive.Files.Keys.Order(StringComparer.Ordinal));
        Assert.Equal("{}", Encoding.UTF8.GetString(archive.Files["result.json"]));
        Assert.Empty(archive.Truncated);
    }

    [Theory]
    [InlineData(TarEntryFormat.Pax)]
    [InlineData(TarEntryFormat.Gnu)]
    [InlineData(TarEntryFormat.Ustar)]
    [InlineData(TarEntryFormat.V7)]
    public async Task EveryTarFlavourIsRead(TarEntryFormat format)
    {
        using var tar = Tar(
            w =>
            {
                TarEntry entry = format switch
                {
                    TarEntryFormat.Gnu => new GnuTarEntry(TarEntryType.RegularFile, "result.json"),
                    TarEntryFormat.Ustar => new UstarTarEntry(TarEntryType.RegularFile, "result.json"),
                    TarEntryFormat.V7 => new V7TarEntry(TarEntryType.V7RegularFile, "result.json"),
                    _ => new PaxTarEntry(TarEntryType.RegularFile, "result.json"),
                };
                entry.DataStream = new MemoryStream("{}"u8.ToArray());
                w.WriteEntry(entry);
            },
            format);

        Assert.Equal("{}", Encoding.UTF8.GetString((await OutputArchiveReader.ReadAsync(tar)).Files["result.json"]));
    }

    [Fact]
    public async Task FilesMayBeAtTheTopOrUnderTheOutputDirectoryAsDockerReturnsThem()
    {
        using var tar = Tar(w =>
        {
            w.WriteEntry(new PaxTarEntry(TarEntryType.Directory, "out/"));
            File(w, "out/result.json", "{}");
            File(w, "./out/shift.bundle", "B");
            File(w, "./changes.patch", "P");
        });

        var archive = await OutputArchiveReader.ReadAsync(tar, "out");

        Assert.Equal(["changes.patch", "result.json", "shift.bundle"], archive.Files.Keys.Order(StringComparer.Ordinal));
    }

    [Theory]
    [InlineData(TarEntryType.SymbolicLink)]
    [InlineData(TarEntryType.HardLink)]
    [InlineData(TarEntryType.CharacterDevice)]
    [InlineData(TarEntryType.BlockDevice)]
    [InlineData(TarEntryType.Fifo)]
    public async Task LinksDevicesAndFifosRefuseTheWholeArchive(TarEntryType type)
    {
        using var tar = Tar(w =>
        {
            File(w, "result.json", "{}");
            var entry = new PaxTarEntry(type, "result.json.link");
            if (type is TarEntryType.SymbolicLink or TarEntryType.HardLink)
            {
                entry.LinkName = "/etc/passwd";
            }

            w.WriteEntry(entry);
        });

        var e = await RefusedAsync(tar);
        Assert.Contains(type.ToString(), e.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task ASymlinkNamedLikeAnAllowedFileIsStillRefused()
    {
        using var tar = Tar(w => w.WriteEntry(new PaxTarEntry(TarEntryType.SymbolicLink, "result.json") { LinkName = "/etc/shadow" }));
        await RefusedAsync(tar);
    }

    [Theory]
    [InlineData("../result.json")]
    [InlineData("out/../../result.json")]
    [InlineData("/etc/passwd")]
    [InlineData("/result.json")]
    [InlineData("C:/Windows/result.json")]
    [InlineData("a\\..\\result.json")]
    public async Task PathTraversalAndAbsolutePathsRefuseTheWholeArchive(string name)
    {
        using var tar = Tar(w => File(w, name, "x"));
        var e = await RefusedAsync(tar, "out");
        Assert.Contains("unsafe path", e.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task ADuplicateOfAnAllowedFileRefusesTheArchive()
    {
        using var tar = Tar(w =>
        {
            File(w, "result.json", "{\"a\":1}");
            File(w, "./result.json", "{\"a\":2}");
        });
        var e = await RefusedAsync(tar);
        Assert.Contains("more than once", e.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task AnOversizeResultIsLeftOutAndFlagged()
    {
        using var tar = Tar(w =>
        {
            File(w, "result.json", new byte[(int)SandboxFiles.ResultJsonMax + 1]);
            File(w, "changes.patch", "ok");
        });

        var archive = await OutputArchiveReader.ReadAsync(tar);

        Assert.DoesNotContain("result.json", archive.Files.Keys);
        Assert.Equal(["result.json"], archive.Truncated);
        Assert.Contains("changes.patch", archive.Files.Keys);
    }

    [Fact]
    public async Task AResultExactlyAtTheLimitIsKept()
    {
        using var tar = Tar(w => File(w, "result.json", new byte[(int)SandboxFiles.ResultJsonMax]));
        var archive = await OutputArchiveReader.ReadAsync(tar);
        Assert.Equal((int)SandboxFiles.ResultJsonMax, archive.Files["result.json"].Length);
        Assert.Empty(archive.Truncated);
    }

    [Fact]
    public async Task AnOversizePatchIsLeftOutAndAnOversizeBundleToo()
    {
        using var tar = Tar(w => File(w, "changes.patch", new byte[(int)SandboxFiles.ChangesPatchMax + 1]));
        var archive = await OutputArchiveReader.ReadAsync(tar);
        Assert.Empty(archive.Files);
        Assert.Equal(["changes.patch"], archive.Truncated);
    }

    [Fact]
    public async Task AnOversizeBundleIsNeverBufferedAndTheArchiveAfterItIsStillRead()
    {
        // 50 MiB + 1 of zeroes costs the test little, and shows the entry after it is still reached.
        using var tar = Tar(w =>
        {
            File(w, "shift.bundle", new byte[(int)SandboxFiles.ShiftBundleMax + 1]);
            File(w, "result.json", "{}");
        });

        var archive = await OutputArchiveReader.ReadAsync(tar);

        Assert.DoesNotContain("shift.bundle", archive.Files.Keys);
        Assert.Equal(["shift.bundle"], archive.Truncated);
        Assert.Equal("{}", Encoding.UTF8.GetString(archive.Files["result.json"]));
    }

    [Fact]
    public async Task AnOversizeTranscriptIsCutAtTheLimitAndFlagged()
    {
        var content = new byte[(int)SandboxFiles.TranscriptMax + 1000];
        Array.Fill(content, (byte)'a');
        using var tar = Tar(w => File(w, "transcript.jsonl", content));

        var archive = await OutputArchiveReader.ReadAsync(tar);

        Assert.Equal((int)SandboxFiles.TranscriptMax, archive.Files["transcript.jsonl"].Length);
        Assert.Equal(["transcript.jsonl"], archive.Truncated);
    }

    [Fact]
    public async Task GarbageIsRefusedNotCrashedOn()
    {
        using var stream = new MemoryStream(Enumerable.Repeat((byte)0x41, 2000).ToArray());
        await Assert.ThrowsAsync<OutputArchiveException>(() => OutputArchiveReader.ReadAsync(stream));
    }

    [Fact]
    public async Task ATruncatedArchiveIsRefused()
    {
        using var whole = Tar(w => File(w, "result.json", new string('x', 5000)));
        var bytes = whole.ToArray()[..1000];
        using var cut = new MemoryStream(bytes);
        await Assert.ThrowsAsync<OutputArchiveException>(() => OutputArchiveReader.ReadAsync(cut));
    }

    [Fact]
    public async Task AnArchiveWithOnlyTheEndMarkerHasNoFilesButZeroBytesIsNotATar()
    {
        using var endMarker = new MemoryStream(new byte[1024]);
        Assert.Empty((await OutputArchiveReader.ReadAsync(endMarker)).Files);

        using var nothing = new MemoryStream();
        await Assert.ThrowsAsync<OutputArchiveException>(() => OutputArchiveReader.ReadAsync(nothing));
    }

    [Fact]
    public async Task ANonSeekableStreamIsReadToo()
    {
        using var tar = Tar(w => File(w, "result.json", "{}"));
        await using var oneWay = new OneWayStream(tar.ToArray());
        var archive = await OutputArchiveReader.ReadAsync(oneWay);
        Assert.Contains("result.json", archive.Files.Keys);
    }

    private sealed class OneWayStream(byte[] bytes) : Stream
    {
        private readonly MemoryStream _inner = new(bytes);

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

        public override int Read(byte[] buffer, int offset, int count) => _inner.Read(buffer, offset, Math.Min(count, 700));

        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();

        public override void SetLength(long value) => throw new NotSupportedException();

        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }
}
