using System.Text.RegularExpressions;
using ChangeRiskAnalyzer.Configuration;
using LibGit2Sharp;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using LibGitChangeKind = LibGit2Sharp.ChangeKind;

namespace ChangeRiskAnalyzer.Git;

/// <summary>
/// Reads diffs and commit history from a Git repository.
/// </summary>
/// <remarks>
/// This is the only type that touches LibGit2Sharp, so everything downstream works on plain
/// records and can be tested without a repository on disk. The tests that do need real history
/// build a throwaway repository rather than mocking this away — see <c>TempGitRepository</c>.
/// </remarks>
public sealed partial class GitRepositoryReader : IDisposable
{
    private readonly Repository _repository;
    private readonly RiskOptions _options;
    private readonly ILogger<GitRepositoryReader> _logger;
    private readonly IReadOnlyList<Regex> _defectPatterns;
    private bool _disposed;

    /// <summary>Opens the repository containing <paramref name="repositoryPath"/>.</summary>
    /// <param name="repositoryPath">A path inside the working tree.</param>
    /// <param name="options">Bound analyzer options.</param>
    /// <param name="logger">Logger.</param>
    /// <exception cref="InvalidOperationException">The path is not inside a Git repository.</exception>
    public GitRepositoryReader(
        string repositoryPath,
        IOptions<AnalyzerOptions> options,
        ILogger<GitRepositoryReader> logger)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(repositoryPath);
        ArgumentNullException.ThrowIfNull(options);

        _options = options.Value.Risk;
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));

        string? discovered = Repository.Discover(Path.GetFullPath(repositoryPath));
        if (discovered is null)
        {
            throw new InvalidOperationException(
                $"'{repositoryPath}' is not inside a Git repository. This tool analyses commit " +
                "history, so it needs one.");
        }

        _repository = new Repository(discovered);

        _defectPatterns = _options.DefectCommitPatterns
            .Select(p => new Regex(p, RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, TimeSpan.FromSeconds(1)))
            .ToArray();
    }

    /// <summary>The absolute path of the repository working directory.</summary>
    public string WorkingDirectory => _repository.Info.WorkingDirectory;

    /// <summary>
    /// Reads the diff between two revisions.
    /// </summary>
    /// <param name="fromRef">
    /// The base revision. When null, the merge base with <paramref name="toRef"/>'s parent is used,
    /// which is the usual "what does this commit change" question.
    /// </param>
    /// <param name="toRef">The head revision. Defaults to <c>HEAD</c>.</param>
    /// <returns>The change set.</returns>
    public ChangeSet ReadChanges(string? fromRef, string? toRef)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);

        Commit head = Resolve(toRef ?? "HEAD")
            ?? throw new InvalidOperationException($"Revision '{toRef ?? "HEAD"}' could not be resolved.");

        Commit? baseCommit = fromRef is null
            ? head.Parents.FirstOrDefault()
            : Resolve(fromRef) ?? throw new InvalidOperationException($"Revision '{fromRef}' could not be resolved.");

        Tree? baseTree = baseCommit?.Tree;

        var compareOptions = new CompareOptions
        {
            // Rename detection matters: without it a moved file reads as a full delete plus a full
            // add, which inflates its diff-size score and loses all of its history.
            Similarity = SimilarityOptions.Renames,
            ContextLines = 3,
        };

        Patch patch = _repository.Diff.Compare<Patch>(baseTree, head.Tree, compareOptions);

        var files = new List<ChangedFile>();
        foreach (PatchEntryChanges entry in patch)
        {
            files.Add(new ChangedFile(
                Normalise(entry.Path),
                entry.OldPath is null || entry.OldPath == entry.Path ? null : Normalise(entry.OldPath),
                MapStatus(entry.Status),
                entry.LinesAdded,
                entry.LinesDeleted,
                ParseHunks(entry.Patch)));
        }

        _logger.LogInformation(
            "Diff {From}..{To}: {FileCount} file(s), +{Added}/-{Deleted}",
            baseCommit?.Sha[..Math.Min(8, baseCommit.Sha.Length)] ?? "(root)",
            head.Sha[..Math.Min(8, head.Sha.Length)],
            files.Count,
            files.Sum(f => f.LinesAdded),
            files.Sum(f => f.LinesDeleted));

        return new ChangeSet(
            files,
            baseCommit?.Sha ?? "(root)",
            head.Sha,
            patch.Content);
    }

    /// <summary>
    /// Reads per-file history facts for the given paths.
    /// </summary>
    /// <param name="paths">Repository-relative paths.</param>
    /// <returns>History keyed by path. Paths with no history map to an empty record.</returns>
    public IReadOnlyDictionary<string, FileHistory> ReadHistory(IEnumerable<string> paths)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        ArgumentNullException.ThrowIfNull(paths);

        var tracked = new HashSet<string>(paths, StringComparer.OrdinalIgnoreCase);
        var commits = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        var authors = new Dictionary<string, HashSet<string>>(StringComparer.OrdinalIgnoreCase);
        var defects = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);

        var walk = _repository.Commits.QueryBy(new CommitFilter
        {
            SortBy = CommitSortStrategies.Topological | CommitSortStrategies.Time,
        }).Take(_options.HistoryCommits);

        foreach (Commit commit in walk)
        {
            Tree? parentTree = commit.Parents.FirstOrDefault()?.Tree;
            TreeChanges changes;

            try
            {
                changes = _repository.Diff.Compare<TreeChanges>(parentTree, commit.Tree);
            }
            catch (LibGit2SharpException ex)
            {
                _logger.LogDebug(ex, "Skipping commit {Sha} whose tree could not be compared", commit.Sha);
                continue;
            }

            // Match against the full message, not just the subject line. Conventional-commit
            // subjects are terse ("chore: address review feedback") and the fact that a commit
            // fixed something is very often only stated in the body — matching the subject alone
            // silently under-counts defect density, which is the highest-weighted risk factor.
            bool isDefectFix = _defectPatterns.Any(p => p.IsMatch(commit.Message ?? string.Empty));

            foreach (TreeEntryChanges change in changes)
            {
                string path = Normalise(change.Path);
                if (!tracked.Contains(path))
                {
                    continue;
                }

                commits[path] = commits.GetValueOrDefault(path) + 1;

                // Identity by email: the same person committing as "S. Pandey" and "Saurabh
                // Pandey" must not read as two owners and inflate the author-spread score.
                string author = commit.Author?.Email ?? commit.Author?.Name ?? "unknown";
                if (!authors.TryGetValue(path, out HashSet<string>? set))
                {
                    set = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                    authors[path] = set;
                }

                set.Add(author);

                if (isDefectFix)
                {
                    defects[path] = defects.GetValueOrDefault(path) + 1;
                }
            }
        }

        return tracked.ToDictionary(
            path => path,
            path => new FileHistory(
                path,
                commits.GetValueOrDefault(path),
                authors.TryGetValue(path, out HashSet<string>? set) ? set.Count : 0,
                defects.GetValueOrDefault(path)),
            StringComparer.OrdinalIgnoreCase);
    }

    /// <inheritdoc />
    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        _repository.Dispose();
    }

    /// <summary>
    /// Extracts the changed line ranges from a unified diff body.
    /// </summary>
    /// <remarks>
    /// Only the new-file side is parsed, because coverage data is also keyed by new-file line
    /// numbers and the two have to line up for the coverage factor to mean anything.
    /// </remarks>
    /// <param name="patchText">The unified diff for one file.</param>
    /// <returns>The hunks.</returns>
    internal static IReadOnlyList<Hunk> ParseHunks(string? patchText)
    {
        if (string.IsNullOrEmpty(patchText))
        {
            return [];
        }

        var hunks = new List<Hunk>();

        foreach (Match match in HunkHeader().Matches(patchText))
        {
            int start = int.Parse(match.Groups["start"].Value, System.Globalization.CultureInfo.InvariantCulture);
            string countText = match.Groups["count"].Value;
            int count = string.IsNullOrEmpty(countText)
                ? 1
                : int.Parse(countText, System.Globalization.CultureInfo.InvariantCulture);

            if (count > 0)
            {
                hunks.Add(new Hunk(start, count));
            }
        }

        return hunks;
    }

    private Commit? Resolve(string revision)
    {
        try
        {
            return _repository.Lookup<Commit>(revision)
                ?? (_repository.Branches[revision]?.Tip)
                ?? (_repository.Head.Tip is { } tip && revision == "HEAD" ? tip : null);
        }
        catch (LibGit2SharpException)
        {
            return null;
        }
    }

    private static string Normalise(string path) => path.Replace('\\', '/');

    private static ChangeKind MapStatus(LibGitChangeKind status) => status switch
    {
        LibGitChangeKind.Added => ChangeKind.Added,
        LibGitChangeKind.Deleted => ChangeKind.Deleted,
        LibGitChangeKind.Renamed => ChangeKind.Renamed,
        LibGitChangeKind.Copied => ChangeKind.Added,
        _ => ChangeKind.Modified,
    };

    [GeneratedRegex(@"^@@ -\d+(?:,\d+)? \+(?<start>\d+)(?:,(?<count>\d+))? @@", RegexOptions.Multiline)]
    private static partial Regex HunkHeader();
}
