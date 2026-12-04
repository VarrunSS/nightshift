namespace Nightshift.Core;

/// <summary>
/// A repo contract that cannot be used. Carries every problem found, not just the first, so the
/// owner can fix the file in one pass.
/// </summary>
public sealed class RepoContractException : Exception
{
    public RepoContractException(IReadOnlyList<string> problems)
        : base(BuildMessage(problems))
    {
        Problems = problems;
    }

    public RepoContractException()
        : this(["the repo contract is invalid"])
    {
    }

    public RepoContractException(string message)
        : this([message])
    {
    }

    public RepoContractException(string message, Exception innerException)
        : base(message, innerException)
    {
        Problems = [message];
    }

    public IReadOnlyList<string> Problems { get; } = [];

    private static string BuildMessage(IReadOnlyList<string> problems) =>
        problems.Count == 1
            ? $".nightshift.yml: {problems[0]}"
            : $".nightshift.yml has {problems.Count} problems: {string.Join("; ", problems)}";
}
