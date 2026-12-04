namespace Nightshift.Tests.Gatekeeper;

/// <summary>A theory that needs a real git. It is skipped, with a reason, on a machine without one.</summary>
[AttributeUsage(AttributeTargets.Method)]
public sealed class GitTheoryAttribute : TheoryAttribute
{
    public GitTheoryAttribute()
    {
        if (!TestGit.Available)
        {
            Skip = "git is not installed or not on PATH, so this test needs it and was skipped";
        }
    }
}
