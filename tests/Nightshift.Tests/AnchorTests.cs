using Nightshift.Core;

namespace Nightshift.Tests;

// In .NET, `$` also matches before a trailing newline, so an id ending in "\n" used to pass. The
// patterns end in `\z` now; these cases keep them there.
[Trait("Category", "Unit")]
public sealed class AnchorTests
{
    [Theory]
    [InlineData("local-20261204-101500-abc123", true)]
    [InlineData("local-20261204-101500-abc123\n", false)]
    [InlineData("abc\r\n", false)]
    [InlineData("", false)]
    public void AShiftIdWithATrailingNewlineIsRefused(string id, bool valid) =>
        Assert.Equal(valid, ShiftId.IsValid(id));
}
