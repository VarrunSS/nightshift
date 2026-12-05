using System.Text;
using System.Text.RegularExpressions;
using YamlDotNet.RepresentationModel;

namespace Nightshift.Tests;

/// <summary>
/// Keeps the project tour (<c>docs/project-tour/</c>), its three commands and the README, CONTRIBUTING and AGENTS
/// honest: every path, <c>path#anchor</c>, <c>npx task</c> name and FAQ id they mention must exist, and the tour
/// keeps its shape. It reads files only, so it runs in a shallow clone. It does not check commit SHAs (a shallow
/// checkout cannot), and it catches broken references, not an answer that went stale while its anchor still
/// resolves: <c>/check-docs-drift</c> covers both.
/// </summary>
[Trait("Category", "Unit")]
public sealed partial class TourTests
{
    private static readonly string[] CommandFiles = ["project-tour", "update-docs", "check-docs-drift"];
    private static readonly string[] RootDocs = ["README.md", "CONTRIBUTING.md", "AGENTS.md"];
    private static readonly string[] StopSections = ["What it is", "Look at this", "Why it matters", "Try it", "Check yourself", "End with"];

    // The top-level places a path in backticks is checked against, and the root files that count as paths.
    private static readonly HashSet<string> TopLevel = new(StringComparer.Ordinal)
    {
        "docs", "src", "tests", "agent-host", "evals", "deploy", "images", "scripts", "dashboard", ".claude", ".github",
    };

    private static readonly HashSet<string> RootFiles = new(StringComparer.Ordinal)
    {
        "README.md", "CONTRIBUTING.md", "AGENTS.md", "CONTEXT.md", "CLAUDE.md", "Taskfile.yml", "nightshift.yml",
        ".nightshift.yml", "lefthook.yml", "package.json", "Nightshift.slnx", ".env.example",
    };

    // Build output and results that are gitignored, so a path under them is correct but need not exist.
    private static readonly string[] GeneratedPrefixes =
        ["docs/scratch/", "evals/results/", "agent-host/dist/", "agent-host/node_modules/", "dashboard/dist/", "dashboard/node_modules/"];

    private static readonly string Root = RepoPaths.Root();

    private static readonly System.Collections.Concurrent.ConcurrentDictionary<string, List<string>> SlugCache = new(StringComparer.Ordinal);

    private sealed record Doc(string Path, string Text);

    private sealed record FaqEntry(string Id, string Body, bool Retired);

    // ---- the checks ----

    [Fact]
    public void EveryCitedPathExists()
    {
        var problems = new List<string>();
        foreach (var doc in Corpus())
        {
            var prose = WithoutFences(doc.Text);
            foreach (var (target, _) in LinkTargets(prose))
            {
                if (target.Length > 0 && !Exists(Resolve(doc.Path, target)))
                {
                    problems.Add($"{doc.Path}: the link target '{target}' does not exist");
                }
            }

            foreach (var span in CodeSpans(prose))
            {
                var path = RepoPathIn(span);
                if (path is not null && !Exists(path))
                {
                    problems.Add($"{doc.Path}: the path '{path}' does not exist");
                }
            }
        }

        Assert.True(problems.Count == 0, string.Join(Environment.NewLine, problems));
    }

    [Fact]
    public void EveryAnchorResolves()
    {
        var problems = new List<string>();
        foreach (var doc in Corpus())
        {
            var prose = WithoutFences(doc.Text);
            foreach (var (target, fragment) in LinkTargets(prose))
            {
                if (fragment.Length == 0)
                {
                    continue;
                }

                var file = target.Length == 0 ? doc.Path : Resolve(doc.Path, target);
                CheckAnchor(doc.Path, file, fragment, problems);
            }

            foreach (var (file, fragment) in Citations(prose))
            {
                CheckAnchor(doc.Path, file, fragment, problems);
                if (file.StartsWith("docs/scratch/", StringComparison.Ordinal) && doc.Path.StartsWith("docs/project-tour/", StringComparison.Ordinal))
                {
                    problems.Add($"{doc.Path}: '{file}#{fragment}' cites docs/scratch, which is never a source");
                }
            }
        }

        Assert.True(problems.Count == 0, string.Join(Environment.NewLine, problems));
    }

    [Fact]
    public void EveryNpxTaskNameIsATask()
    {
        var tasks = TaskNames();
        Assert.Contains("test-short", tasks);
        Assert.DoesNotContain("run-e2e", tasks); // internal: it cannot be run from the command line

        var problems = new List<string>();
        foreach (var doc in Corpus())
        {
            foreach (Match match in NpxTask().Matches(doc.Text))
            {
                var name = match.Groups["name"].Value;
                if (!tasks.Contains(name))
                {
                    problems.Add($"{doc.Path}: 'npx task {name}' is not a task in Taskfile.yml");
                }
            }
        }

        Assert.True(problems.Count == 0, string.Join(Environment.NewLine, problems));
    }

    [Fact]
    public void FaqEntriesAreWellFormed()
    {
        var (entries, problems) = ParseFaq();
        Assert.True(entries.Count >= 25, $"expected about 30 FAQ entries, found {entries.Count}");

        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var entry in entries)
        {
            if (!seen.Add(entry.Id))
            {
                problems.Add($"faq.md: the id {entry.Id} is used twice");
            }

            if (entry.Retired)
            {
                continue;
            }

            var body = entry.Body;
            var also = body.IndexOf("**Also asked as:**", StringComparison.Ordinal);
            var answer = body.IndexOf("**Answer:**", StringComparison.Ordinal);
            var open = body.IndexOf("<!-- answer -->", StringComparison.Ordinal);
            var close = body.IndexOf("<!-- /answer -->", StringComparison.Ordinal);
            var sources = body.IndexOf("**Sources:**", StringComparison.Ordinal);
            if (also < 0 || !(also < answer && answer < open && open < close && close < sources))
            {
                problems.Add($"faq.md {entry.Id}: needs 'Also asked as', 'Answer' (with answer markers) and 'Sources', in that order");
                continue;
            }

            if (body[(open + "<!-- answer -->".Length)..close].Trim().Length == 0)
            {
                problems.Add($"faq.md {entry.Id}: the answer is empty");
            }

            if (!Bullets(body[also..answer]).Any())
            {
                problems.Add($"faq.md {entry.Id}: 'Also asked as' has no phrasing");
            }

            var sourceBullets = Bullets(body[sources..]).ToList();
            if (sourceBullets.Count == 0)
            {
                problems.Add($"faq.md {entry.Id}: it has no source");
            }

            foreach (var bullet in sourceBullets)
            {
                var match = SourceBullet().Match("- " + bullet);
                if (!match.Success)
                {
                    problems.Add($"faq.md {entry.Id}: the source '{bullet}' is not a 'path.md#anchor'");
                }
                else if (match.Groups["path"].Value.StartsWith("docs/scratch/", StringComparison.Ordinal)
                    || match.Groups["path"].Value.StartsWith("docs/superpowers/", StringComparison.Ordinal))
                {
                    problems.Add($"faq.md {entry.Id}: '{bullet}' is not a source (scratch is never one, and the plans are history)");
                }
            }
        }

        Assert.True(problems.Count == 0, string.Join(Environment.NewLine, problems));
    }

    [Fact]
    public void EveryFaqIdCitedByTheTourExists()
    {
        var (entries, _) = ParseFaq();
        var live = entries.Where(e => !e.Retired).Select(e => e.Id).ToHashSet(StringComparer.Ordinal);
        var problems = new List<string>();
        foreach (var doc in Corpus().Where(d => d.Path.StartsWith("docs/project-tour/", StringComparison.Ordinal) && d.Path != "docs/project-tour/faq.md"))
        {
            foreach (Match match in FaqId().Matches(doc.Text))
            {
                if (!live.Contains(match.Value))
                {
                    problems.Add($"{doc.Path}: {match.Value} is not a live entry in faq.md");
                }
            }
        }

        Assert.True(problems.Count == 0, string.Join(Environment.NewLine, problems));
    }

    [Fact]
    public void EachStopHasItsSectionsAndLinksToTheNext()
    {
        var stops = StopFiles();
        var problems = new List<string>();
        Assert.NotEmpty(stops);
        Assert.Equal(Enumerable.Range(1, stops.Count), stops.Select(s => s.Number));

        foreach (var (number, name) in stops)
        {
            var doc = Corpus().Single(d => d.Path == $"docs/project-tour/{name}");
            var lines = WithoutFences(doc.Text).Split('\n');
            var h1 = lines.Where(l => l.StartsWith("# ", StringComparison.Ordinal)).ToList();
            var title = h1.Count == 1 ? StopTitle().Match(h1[0][2..]) : Match.Empty;
            if (!title.Success || int.Parse(title.Groups["n"].Value, System.Globalization.CultureInfo.InvariantCulture) != number)
            {
                problems.Add($"{doc.Path}: the title must be '# Stop {number}: <name>'");
            }

            var h2 = lines.Where(l => l.StartsWith("## ", StringComparison.Ordinal)).Select(l => l[3..].Trim()).ToList();
            if (!h2.SequenceEqual(StopSections))
            {
                problems.Add($"{doc.Path}: the sections must be exactly {string.Join(", ", StopSections)}; found {string.Join(", ", h2)}");
                continue;
            }

            if (!Citations(WithoutFences(doc.Text)).Any())
            {
                problems.Add($"{doc.Path}: it cites no doc section (a `path#anchor`)");
            }

            if (!FaqId().IsMatch(Section(doc.Text, "Check yourself")))
            {
                problems.Add($"{doc.Path}: 'Check yourself' cites no FAQ id");
            }

            var endWith = Section(doc.Text, "End with");
            var expected = number < stops.Count ? $"/project-tour {number + 1}" : "/project-tour";
            if (!endWith.Contains(expected, StringComparison.Ordinal))
            {
                problems.Add($"{doc.Path}: 'End with' must mention `{expected}`");
            }
        }

        Assert.True(problems.Count == 0, string.Join(Environment.NewLine, problems));
    }

    [Fact]
    public void TheCommandAndTheReadmeListExactlyTheStopFiles()
    {
        var files = StopFiles().Select(s => s.Name).ToHashSet(StringComparer.Ordinal);
        var command = Corpus().Single(d => d.Path == ".claude/commands/project-tour.md");
        var inCommand = CommandStopFile().Matches(command.Text).Select(m => m.Groups["file"].Value).ToHashSet(StringComparer.Ordinal);
        Assert.Equal(files.Order(StringComparer.Ordinal), inCommand.Order(StringComparer.Ordinal));

        var readme = Corpus().Single(d => d.Path == "docs/project-tour/README.md");
        var inReadme = ReadmeStopLink().Matches(readme.Text).Select(m => m.Groups["file"].Value).ToHashSet(StringComparer.Ordinal);
        Assert.Equal(files.Order(StringComparer.Ordinal), inReadme.Order(StringComparer.Ordinal));
    }

    [Fact]
    public void TheCommandFilesHaveTheirFrontmatter()
    {
        var problems = new List<string>();
        foreach (var name in CommandFiles)
        {
            var text = Corpus().Single(d => d.Path == $".claude/commands/{name}.md").Text;
            var frontmatter = Frontmatter().Match(text);
            if (!frontmatter.Success || !frontmatter.Groups["body"].Value.Contains("description: ", StringComparison.Ordinal))
            {
                problems.Add($"{name}.md: it needs a '---' frontmatter block with a description");
            }
        }

        var tour = Corpus().Single(d => d.Path == ".claude/commands/project-tour.md").Text;
        var hint = $"argument-hint: [stop 1-{StopFiles().Count}]";
        if (!tour.Contains(hint, StringComparison.Ordinal))
        {
            problems.Add($"project-tour.md: the frontmatter must say '{hint}'");
        }

        Assert.True(problems.Count == 0, string.Join(Environment.NewLine, problems));
    }

    [Fact]
    public void TheCommandIsNeverNamedBare()
    {
        var offenders = Corpus().Where(d => BareTour().IsMatch(d.Text)).Select(d => d.Path).ToList();
        Assert.True(offenders.Count == 0, "the bare /tour appears in: " + string.Join(", ", offenders));
    }

    // ---- the helpers' own tests ----

    [Theory]
    [InlineData("The Gatekeeper's checks", "the-gatekeepers-checks")]
    [InlineData("What runs today: host mode (slice 1)", "what-runs-today-host-mode-slice-1")]
    [InlineData("SSE: `GET /api/v1/stream`", "sse-get-apiv1stream")]
    [InlineData("`.nightshift.yml`, the repo contract", "nightshiftyml-the-repo-contract")]
    [InlineData("Amended (2026-12-04, slice 4A: the Docker backend)", "amended-2026-12-04-slice-4a-the-docker-backend")]
    [InlineData("I want to...", "i-want-to")]
    [InlineData("See [the docs](docs/x.md) now", "see-the-docs-now")]
    public void HeadingsBecomeGitHubSlugs(string heading, string slug) => Assert.Equal(slug, Slug(heading));

    [Fact]
    public void ARepeatedHeadingGetsADashNumber()
    {
        var slugs = Slugs("# Top\n## Same\n## Same\n## Same\n");
        Assert.Equal(["top", "same", "same-1", "same-2"], slugs);
    }

    [Fact]
    public void AHeadingInsideACodeFenceIsNotAHeading()
    {
        Assert.Equal(["real"], Slugs("## Real\n```sh\n# a comment\n```\n"));
    }

    [Theory]
    [InlineData("run /tour now", true)]
    [InlineData("`/tour 3`", true)]
    [InlineData("/tour", true)]
    [InlineData("run /project-tour now", false)]
    [InlineData("docs/tour/x.md", false)]
    [InlineData("the /tourist trap", false)]
    public void TheBareCommandNameIsFound(string text, bool found) => Assert.Equal(found, BareTour().IsMatch(text));

    // ---- reading the files ----

    private static List<Doc> Corpus()
    {
        var docs = new List<Doc>();
        var tourDir = Path.Combine(Root, "docs", "project-tour");
        Assert.True(Directory.Exists(tourDir), "docs/project-tour/ does not exist");
        foreach (var file in Directory.EnumerateFiles(tourDir, "*.md").Order(StringComparer.Ordinal))
        {
            docs.Add(Load("docs/project-tour/" + Path.GetFileName(file)));
        }

        docs.AddRange(CommandFiles.Select(name => Load($".claude/commands/{name}.md")));
        docs.AddRange(RootDocs.Select(Load));
        return docs;
    }

    private static Doc Load(string relative) =>
        new(relative, File.ReadAllText(Path.Combine(Root, relative.Replace('/', Path.DirectorySeparatorChar)), Encoding.UTF8).Replace("\r\n", "\n", StringComparison.Ordinal));

    private static List<(int Number, string Name)> StopFiles() =>
        Directory.EnumerateFiles(Path.Combine(Root, "docs", "project-tour"), "*.md")
            .Select(file => Path.GetFileName(file))
            .Where(n => StopFileName().IsMatch(n))
            .Order(StringComparer.Ordinal)
            .Select(n => (int.Parse(n[..2], System.Globalization.CultureInfo.InvariantCulture), n))
            .ToList();

    private static bool Exists(string relative)
    {
        var path = Path.Combine(Root, relative.TrimEnd('/').Replace('/', Path.DirectorySeparatorChar));
        return File.Exists(path) || Directory.Exists(path);
    }

    /// <summary>A link target, relative to the file that holds it, as a path from the repo root.</summary>
    private static string Resolve(string docPath, string target)
    {
        var directory = Path.GetDirectoryName(docPath.Replace('/', Path.DirectorySeparatorChar)) ?? string.Empty;
        var full = Path.GetFullPath(Path.Combine(Root, directory, target.Replace('/', Path.DirectorySeparatorChar)));
        return Path.GetRelativePath(Root, full).Replace('\\', '/');
    }

    private static HashSet<string> TaskNames()
    {
        var yaml = new YamlStream();
        using var reader = new StringReader(File.ReadAllText(Path.Combine(Root, "Taskfile.yml")));
        yaml.Load(reader);
        var root = (YamlMappingNode)yaml.Documents[0].RootNode;
        var tasks = (YamlMappingNode)root.Children[new YamlScalarNode("tasks")];
        var names = new HashSet<string>(StringComparer.Ordinal);
        foreach (var task in tasks.Children)
        {
            var isInternal = task.Value is YamlMappingNode map
                && map.Children.TryGetValue(new YamlScalarNode("internal"), out var flag)
                && flag is YamlScalarNode { Value: "true" };
            if (!isInternal && task.Key is YamlScalarNode { Value: { } name })
            {
                names.Add(name);
            }
        }

        return names;
    }

    private static void CheckAnchor(string docPath, string file, string fragment, List<string> problems)
    {
        if (!Exists(file))
        {
            problems.Add($"{docPath}: '{file}#{fragment}' points at a file that does not exist");
        }
        else if (file.EndsWith(".md", StringComparison.Ordinal) && !SlugCache.GetOrAdd(file, f => Slugs(Load(f).Text)).Contains(fragment))
        {
            problems.Add($"{docPath}: '{file}#{fragment}' does not match any heading in {file}");
        }
    }

    private static string Section(string text, string heading)
    {
        var lines = WithoutFences(text).Split('\n');
        var start = Array.FindIndex(lines, l => l.TrimEnd() == "## " + heading);
        if (start < 0)
        {
            return string.Empty;
        }

        var body = lines.Skip(start + 1).TakeWhile(l => !l.StartsWith("## ", StringComparison.Ordinal));
        return string.Join('\n', body);
    }

    private static (List<FaqEntry> Entries, List<string> Problems) ParseFaq()
    {
        var problems = new List<string>();
        var entries = new List<FaqEntry>();
        string? id = null;
        var body = new StringBuilder();
        var inFence = false;

        void Flush()
        {
            if (id is not null)
            {
                var text = body.ToString();
                entries.Add(new FaqEntry(id, text, text.Contains("\n**Retired:**", StringComparison.Ordinal)));
            }

            body.Clear();
        }

        foreach (var line in Load("docs/project-tour/faq.md").Text.Split('\n'))
        {
            if (FenceLine().IsMatch(line))
            {
                inFence = !inFence;
            }

            if (!inFence && line.StartsWith("## ", StringComparison.Ordinal))
            {
                Flush();
                var heading = FaqHeading().Match(line);
                if (heading.Success)
                {
                    id = heading.Groups["id"].Value;
                }
                else
                {
                    id = null;
                    if (line != "## Rules")
                    {
                        problems.Add($"faq.md: the heading '{line}' is neither '## Q-AREA-NNN: <question>' nor '## Rules'");
                    }
                }

                continue;
            }

            if (id is not null)
            {
                body.Append('\n').Append(line);
            }
        }

        Flush();
        return (entries, problems);
    }

    private static IEnumerable<string> Bullets(string block) =>
        block.Split('\n').Select(l => l.TrimEnd()).Where(l => l.StartsWith("- ", StringComparison.Ordinal) && l.Length > 2).Select(l => l[2..]);

    // ---- reading markdown ----

    /// <summary>The text with fenced code blocks blanked out, so line counts stay the same.</summary>
    private static string WithoutFences(string text)
    {
        var inFence = false;
        var lines = text.Split('\n');
        for (var i = 0; i < lines.Length; i++)
        {
            if (FenceLine().IsMatch(lines[i]))
            {
                inFence = !inFence;
                lines[i] = string.Empty;
            }
            else if (inFence)
            {
                lines[i] = string.Empty;
            }
        }

        return string.Join('\n', lines);
    }

    private static IEnumerable<(string Target, string Fragment)> LinkTargets(string prose)
    {
        foreach (Match match in MarkdownLink().Matches(prose))
        {
            var raw = match.Groups["target"].Value;
            if (raw.StartsWith("http://", StringComparison.Ordinal) || raw.StartsWith("https://", StringComparison.Ordinal) || raw.StartsWith("mailto:", StringComparison.Ordinal))
            {
                continue;
            }

            var hash = raw.IndexOf('#', StringComparison.Ordinal);
            yield return hash < 0 ? (raw, string.Empty) : (raw[..hash], raw[(hash + 1)..]);
        }
    }

    private static IEnumerable<string> CodeSpans(string prose) =>
        CodeSpan().Matches(MarkdownLink().Replace(prose, "]")).Select(m => m.Groups["code"].Value);

    /// <summary>Every <c>path.md#anchor</c> in a code span, plus a bare one as a whole list item (the FAQ's sources).</summary>
    private static IEnumerable<(string File, string Fragment)> Citations(string prose)
    {
        foreach (var span in CodeSpans(prose))
        {
            var match = Citation().Match(span);
            if (match.Success)
            {
                yield return (match.Groups["path"].Value, match.Groups["frag"].Value);
            }
        }

        foreach (Match match in SourceBullet().Matches(prose))
        {
            yield return (match.Groups["path"].Value, match.Groups["frag"].Value);
        }
    }

    /// <summary>The repo path a code span names, or null if it is not one (a placeholder, a command, a generated file).</summary>
    private static string? RepoPathIn(string span)
    {
        // A path#anchor is checked as a citation, and a placeholder or a command is not a plain path.
        if (!PlainPath().IsMatch(span) || Citation().IsMatch(span))
        {
            return null;
        }

        var path = span.TrimEnd('/');
        var first = path.Split('/')[0];
        var isPath = TopLevel.Contains(first) || (!path.Contains('/', StringComparison.Ordinal) && RootFiles.Contains(path));
        return isPath && !GeneratedPrefixes.Any(prefix => (path + "/").StartsWith(prefix, StringComparison.Ordinal)) ? path : null;
    }

    private static string Slug(string heading)
    {
        var text = LinkText().Replace(heading, "${t}").Replace("`", string.Empty, StringComparison.Ordinal).Trim().ToLowerInvariant();
        return NotSlugCharacter().Replace(text, string.Empty).Replace(' ', '-');
    }

    private static List<string> Slugs(string markdown)
    {
        var counts = new Dictionary<string, int>(StringComparer.Ordinal);
        var slugs = new List<string>();
        foreach (var line in WithoutFences(markdown.Replace("\r\n", "\n", StringComparison.Ordinal)).Split('\n'))
        {
            var heading = HeadingLine().Match(line);
            if (!heading.Success)
            {
                continue;
            }

            var slug = Slug(heading.Groups["text"].Value);
            counts.TryGetValue(slug, out var seen);
            counts[slug] = seen + 1;
            slugs.Add(seen == 0 ? slug : $"{slug}-{seen}");
        }

        return slugs;
    }

    // ---- patterns ----

    [GeneratedRegex(@"^\s{0,3}(```|~~~)")]
    private static partial Regex FenceLine();

    [GeneratedRegex(@"^#{1,6}[ \t]+(?<text>\S.*?)[ \t]*\z")]
    private static partial Regex HeadingLine();

    // [text](target); the target has no space, so a link with a title is not followed.
    [GeneratedRegex(@"\]\((?<target>[^)\s]+)\)")]
    private static partial Regex MarkdownLink();

    // [text](target) inside a heading: keep the text.
    [GeneratedRegex(@"\[(?<t>[^\]]*)\]\([^)]*\)")]
    private static partial Regex LinkText();

    [GeneratedRegex(@"`(?<code>[^`\n]+)`")]
    private static partial Regex CodeSpan();

    // GitHub keeps letters, numbers, underscores, hyphens and spaces, and drops the rest.
    [GeneratedRegex(@"[^\p{L}\p{N}_\- ]")]
    private static partial Regex NotSlugCharacter();

    [GeneratedRegex(@"\A[A-Za-z0-9_.][A-Za-z0-9_./-]*\z")]
    private static partial Regex PlainPath();

    [GeneratedRegex(@"\A(?<path>[A-Za-z0-9_./-]+\.md)#(?<frag>[A-Za-z0-9_-]+)\z")]
    private static partial Regex Citation();

    [GeneratedRegex(@"^- (?<path>[A-Za-z0-9_./-]+\.md)#(?<frag>[A-Za-z0-9_-]+)(?=
|\z)", RegexOptions.Multiline)]
    private static partial Regex SourceBullet();

    [GeneratedRegex(@"npx(?:\.cmd)?[ \t]+task[ \t]+(?<name>[a-z][a-z0-9:_-]*)")]
    private static partial Regex NpxTask();

    [GeneratedRegex(@"\bQ-[A-Z]{2,10}-\d{3}\b")]
    private static partial Regex FaqId();

    [GeneratedRegex(@"\A## (?<id>Q-[A-Z]{2,10}-\d{3}): \S.*\z")]
    private static partial Regex FaqHeading();

    [GeneratedRegex(@"\A\d\d-[a-z0-9-]+\.md\z")]
    private static partial Regex StopFileName();

    [GeneratedRegex(@"\AStop (?<n>\d+): \S.*\z")]
    private static partial Regex StopTitle();

    [GeneratedRegex(@"docs/project-tour/(?<file>\d\d-[a-z0-9-]+\.md)")]
    private static partial Regex CommandStopFile();

    [GeneratedRegex(@"\((?<file>\d\d-[a-z0-9-]+\.md)\)")]
    private static partial Regex ReadmeStopLink();

    [GeneratedRegex(@"\A---\n(?<body>.*?)\n---\n", RegexOptions.Singleline)]
    private static partial Regex Frontmatter();

    // The command is /project-tour everywhere. A slash directly before "tour", not part of a longer word or
    // path, is the short name.
    [GeneratedRegex(@"(?<![\w-])/tour\b")]
    private static partial Regex BareTour();
}
