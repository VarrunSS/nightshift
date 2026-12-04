namespace Nightshift.Core.Evals;

/// <summary>
/// An eval case that cannot be used. Carries every problem found, not just the first, so the author
/// can fix the case in one pass.
/// </summary>
public sealed class EvalCaseException : Exception
{
    public EvalCaseException(IReadOnlyList<string> problems)
        : base(BuildMessage(problems))
    {
        Problems = problems;
    }

    public EvalCaseException()
        : this(["the eval case is invalid"])
    {
    }

    public EvalCaseException(string message)
        : this([message])
    {
    }

    public EvalCaseException(string message, Exception innerException)
        : base(message, innerException)
    {
        Problems = [message];
    }

    public IReadOnlyList<string> Problems { get; } = [];

    private static string BuildMessage(IReadOnlyList<string> problems) =>
        problems.Count == 1
            ? $"eval case: {problems[0]}"
            : $"eval case has {problems.Count} problems: {string.Join("; ", problems)}";
}
