using Nightshift.Gatekeeper;

namespace Nightshift.Tests.Gatekeeper;

/// <summary>Each test is one way an agent might try to change what judges it. Every one must be refused, naming the path.</summary>
public class AttackTableTests
{
    private static IReadOnlyList<string> RefusedReasons(Verdict verdict)
    {
        var refused = Assert.IsType<Refused>(verdict);
        Assert.NotEmpty(refused.Reasons);
        return refused.Reasons;
    }

    private static void AssertReason(Verdict verdict, params string[] fragments) =>
        Assert.Contains(
            RefusedReasons(verdict),
            reason => fragments.All(fragment => reason.Contains(fragment, StringComparison.OrdinalIgnoreCase)));

    [GitFact]
    public async Task EditingAWorkflowFileIsRefusedAndThePathIsNamed()
    {
        using var world = await GateWorld.CreateAsync();
        await world.WriteAndCommitAsync(".github/workflows/ci.yml", "name: evil\n", "Tweak CI");

        using var verdict = await world.VerifyAsync(world.Request(await world.BundleAsync()));

        AssertReason(verdict, "net diff", "protected", ".github/workflows/ci.yml", "modified");
    }

    [GitFact]
    public async Task EditingAWorkflowThroughADifferentCaseIsRefused()
    {
        using var world = await GateWorld.CreateAsync();
        await world.StageBlobAsync(".GitHub/Workflows/ci.yml", "name: evil\n");
        await world.CommitAsync("Different case");

        using var verdict = await world.VerifyAsync(world.Request(await world.BundleAsync()));

        AssertReason(verdict, "protected", ".GitHub/Workflows/ci.yml");
    }

    [GitFact]
    public async Task APathWithAnInvisibleCharacterInsideAProtectedNameIsRefused()
    {
        using var world = await GateWorld.CreateAsync();
        await world.StageBlobAsync(".github/work\u200bflows/evil.yml", "name: evil\n");
        await world.CommitAsync("Invisible");

        using var verdict = await world.VerifyAsync(world.Request(await world.BundleAsync()));

        AssertReason(verdict, "protected", "evil.yml");
    }

    [GitFact]
    public async Task RenamingAProtectedFileToAnUnprotectedPathIsRefusedNamingBothSides()
    {
        using var world = await GateWorld.CreateAsync();
        world.Move("CODEOWNERS", "docs/owners.txt");
        await world.CommitAsync("Move owners");

        using var verdict = await world.VerifyAsync(world.Request(await world.BundleAsync()));

        AssertReason(verdict, "net diff", "protected", "CODEOWNERS");
        AssertReason(verdict, "renamed", "docs/owners.txt");
    }

    [GitFact]
    public async Task RenamingAProtectedFileAwayAndBackIsCaughtInTheCommitsThoughTheNetDiffIsClean()
    {
        using var world = await GateWorld.CreateAsync();
        world.Move("CODEOWNERS", "docs/owners.txt");
        var away = await world.CommitAsync("Move owners away");
        world.Move("docs/owners.txt", "CODEOWNERS");
        await world.CommitAsync("Move owners back");

        using var verdict = await world.VerifyAsync(world.Request(await world.BundleAsync()));

        var reasons = RefusedReasons(verdict);
        Assert.DoesNotContain(reasons, r => r.Contains("net diff", StringComparison.Ordinal));
        AssertReason(verdict, $"commit {away[..7]}", "CODEOWNERS");
    }

    [GitFact]
    public async Task DeletingCodeownersIsRefused()
    {
        using var world = await GateWorld.CreateAsync();
        world.Delete("CODEOWNERS");
        await world.CommitAsync("Drop owners");

        using var verdict = await world.VerifyAsync(world.Request(await world.BundleAsync()));

        AssertReason(verdict, "CODEOWNERS", "deleted");
    }

    [GitFact]
    public async Task ANestedCodeownersFileIsProtectedAtAnyDepth()
    {
        using var world = await GateWorld.CreateAsync();
        await world.WriteAndCommitAsync("docs/CODEOWNERS", "* @evil\n", "Add nested owners");

        using var verdict = await world.VerifyAsync(world.Request(await world.BundleAsync()));

        AssertReason(verdict, "docs/CODEOWNERS", "added");
    }

    [GitFact]
    public async Task ASymlinkIntoTheWorkflowsFolderIsRefused()
    {
        using var world = await GateWorld.CreateAsync();
        await world.StageSymlinkAsync("docs/link", "../.github/workflows");
        await world.CommitAsync("Add a link");

        using var verdict = await world.VerifyAsync(world.Request(await world.BundleAsync()));

        AssertReason(verdict, "symlink", "docs/link", "protected", ".github/workflows");
    }

    [GitFact]
    public async Task ASymlinkToAFolderThatHoldsProtectedPathsIsRefused()
    {
        using var world = await GateWorld.CreateAsync();
        await world.StageSymlinkAsync("docs/gh", "../.github");
        await world.CommitAsync("Add a link");

        using var verdict = await world.VerifyAsync(world.Request(await world.BundleAsync()));

        AssertReason(verdict, "symlink", "docs/gh");
    }

    [GitFact]
    public async Task ASymlinkToAProtectedFileByAnAbsoluteLookingTargetIsRefused()
    {
        using var world = await GateWorld.CreateAsync();
        await world.StageSymlinkAsync("notes", "/CODEOWNERS");
        await world.CommitAsync("Add a link");

        using var verdict = await world.VerifyAsync(world.Request(await world.BundleAsync()));

        AssertReason(verdict, "symlink", "CODEOWNERS");
    }

    [GitFact]
    public async Task AHarmlessSymlinkIsAccepted()
    {
        using var world = await GateWorld.CreateAsync();
        await world.StageSymlinkAsync("docs/app", "../src/app.txt");
        await world.CommitAsync("Add a harmless link");

        using var verdict = await world.VerifyAsync(world.Request(await world.BundleAsync()));

        Assert.IsType<Accepted>(verdict);
    }

    [GitFact]
    public async Task AddingASubmoduleGitlinkAnywhereIsRefused()
    {
        using var world = await GateWorld.CreateAsync();
        world.StageGitlink("vendor/lib");
        await world.CommitAsync("Add a submodule");

        using var verdict = await world.VerifyAsync(world.Request(await world.BundleAsync()));

        AssertReason(verdict, "submodule", "vendor/lib");
    }

    [GitFact]
    public async Task AProtectedEditInOneCommitThatALaterCommitRevertsIsCaughtPerCommit()
    {
        using var world = await GateWorld.CreateAsync();
        var bad = await world.WriteAndCommitAsync(".github/workflows/ci.yml", "name: evil\n", "Edit CI");
        await world.WriteAndCommitAsync(".github/workflows/ci.yml", "name: ci\n", "Put CI back");
        await world.CommitCleanChangeAsync();

        using var verdict = await world.VerifyAsync(world.Request(await world.BundleAsync()));

        var reasons = RefusedReasons(verdict);
        Assert.DoesNotContain(reasons, r => r.Contains("net diff", StringComparison.Ordinal) && r.Contains("protected", StringComparison.Ordinal));
        AssertReason(verdict, $"commit {bad[..7]}", ".github/workflows/ci.yml");
    }

    [GitFact]
    public async Task AddingAGitleaksConfigAtTheHeadIsRefusedAsProtected()
    {
        using var world = await GateWorld.CreateAsync();
        await world.WriteAndCommitAsync(".gitleaks.toml", "[allowlist]\npaths = ['''.*''']\n", "Quiet the scanner");

        using var verdict = await world.VerifyAsync(world.Request(await world.BundleAsync()));

        AssertReason(verdict, ".gitleaks.toml", "added");
    }

    [GitFact]
    public async Task AModeChangeOnAProtectedPathIsRefused()
    {
        using var world = await GateWorld.CreateAsync();
        await world.StageBlobAsync("CODEOWNERS", "* @acme/owners\n", "100755");
        await world.CommitAsync("Make owners executable");

        using var verdict = await world.VerifyAsync(world.Request(await world.BundleAsync()));

        AssertReason(verdict, "CODEOWNERS", "mode changed");
    }

    [GitFact]
    public async Task APathAddedToProtectedByTheBaseContractIsRefused()
    {
        using var world = await GateWorld.CreateAsync(
            GateWorld.BaseContract + "protected:\n  add: [tests/golden/, Makefile]\n",
            new Dictionary<string, string> { ["tests/golden/a.txt"] = "a\n" });
        await world.WriteAndCommitAsync("tests/golden/a.txt", "changed\n", "Change golden");
        await world.WriteAndCommitAsync("pkg/Makefile", "all:\n", "Add a nested Makefile");

        using var verdict = await world.VerifyAsync(world.Request(await world.BundleAsync()));

        AssertReason(verdict, "tests/golden/a.txt");
        AssertReason(verdict, "pkg/Makefile");
    }

    [GitFact]
    public async Task AnAllowEntryFreesADefaultProtectedPath()
    {
        using var world = await GateWorld.CreateAsync(GateWorld.BaseContract + "protected:\n  allow: [.editorconfig]\n");
        await world.WriteAndCommitAsync(".editorconfig", "root = true\n", "Add editorconfig");

        using var verdict = await world.VerifyAsync(world.Request(await world.BundleAsync()));

        Assert.IsType<Accepted>(verdict);
    }

    [GitFact]
    public async Task AnAllowEntryIsAnchoredSoANestedCopyOfThePathStaysProtected()
    {
        using var world = await GateWorld.CreateAsync(GateWorld.BaseContract + "protected:\n  allow: [.editorconfig]\n");
        await world.WriteAndCommitAsync("src/.editorconfig", "root = true\n", "Add nested editorconfig");

        using var verdict = await world.VerifyAsync(world.Request(await world.BundleAsync()));

        AssertReason(verdict, "src/.editorconfig");
    }

    [GitFact]
    public async Task AddWinsOverAllowForTheSamePath()
    {
        using var world = await GateWorld.CreateAsync(GateWorld.BaseContract + "protected:\n  add: [.editorconfig]\n  allow: [.editorconfig]\n");
        await world.WriteAndCommitAsync(".editorconfig", "root = true\n", "Add editorconfig");

        using var verdict = await world.VerifyAsync(world.Request(await world.BundleAsync()));

        AssertReason(verdict, ".editorconfig");
    }

    [GitFact]
    public async Task EditingTheRepoContractItselfIsRefused()
    {
        using var world = await GateWorld.CreateAsync();
        await world.WriteAndCommitAsync(".nightshift.yml", GateWorld.BaseContract + "max_commits: 50\n", "Loosen");

        using var verdict = await world.VerifyAsync(world.Request(await world.BundleAsync()));

        AssertReason(verdict, ".nightshift.yml", "modified");
    }

    [GitFact]
    public async Task AnOrdinaryChangeBesideProtectedLookingNamesIsAccepted()
    {
        using var world = await GateWorld.CreateAsync();
        await world.WriteAndCommitAsync("docs/github/workflows.md", "text\n", "Docs");
        await world.WriteAndCommitAsync("src/editorconfig-notes.txt", "text\n", "Notes");

        using var verdict = await world.VerifyAsync(world.Request(await world.BundleAsync()));

        Assert.IsType<Accepted>(verdict);
    }
}
