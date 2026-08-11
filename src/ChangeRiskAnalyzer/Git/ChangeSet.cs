namespace ChangeRiskAnalyzer.Git;

/// <summary>How a file was affected by the change.</summary>
public enum ChangeKind
{
    /// <summary>The file is new.</summary>
    Added = 0,

    /// <summary>The file's contents changed.</summary>
    Modified = 1,

    /// <summary>The file was deleted.</summary>
    Deleted = 2,

    /// <summary>The file was renamed, possibly with edits.</summary>
    Renamed = 3,
}

/// <summary>One contiguous block of changed lines.</summary>
/// <param name="StartLine">First changed line in the new file, 1-based.</param>
/// <param name="LineCount">How many lines the hunk spans.</param>
public sealed record Hunk(int StartLine, int LineCount)
{
    /// <summary>Every line number this hunk covers.</summary>
    public IEnumerable<int> Lines => Enumerable.Range(StartLine, LineCount);
}

/// <summary>One file in the diff.</summary>
/// <param name="Path">Repository-relative path, forward-slashed.</param>
/// <param name="OldPath">The previous path when the file was renamed.</param>
/// <param name="Kind">How the file was affected.</param>
/// <param name="LinesAdded">Lines added.</param>
/// <param name="LinesDeleted">Lines deleted.</param>
/// <param name="Hunks">The changed line ranges in the new file.</param>
public sealed record ChangedFile(
    string Path,
    string? OldPath,
    ChangeKind Kind,
    int LinesAdded,
    int LinesDeleted,
    IReadOnlyList<Hunk> Hunks)
{
    /// <summary>Total lines touched.</summary>
    public int LinesChanged => LinesAdded + LinesDeleted;

    /// <summary>Whether this is a C# source file the Roslyn pass can reason about.</summary>
    public bool IsCSharp => Path.EndsWith(".cs", StringComparison.OrdinalIgnoreCase);
}

/// <summary>The complete set of changes being analysed.</summary>
/// <param name="Files">Every changed file.</param>
/// <param name="FromRef">The base revision.</param>
/// <param name="ToRef">The head revision.</param>
/// <param name="UnifiedDiff">The raw unified diff, used for the LLM pass and for hashing.</param>
public sealed record ChangeSet(
    IReadOnlyList<ChangedFile> Files,
    string FromRef,
    string ToRef,
    string UnifiedDiff)
{
    /// <summary>Total lines touched across every file.</summary>
    public int TotalLinesChanged => Files.Sum(f => f.LinesChanged);
}

/// <summary>Per-file facts drawn from commit history.</summary>
/// <param name="Path">Repository-relative path.</param>
/// <param name="CommitCount">Commits touching the file within the history window.</param>
/// <param name="DistinctAuthors">Distinct author identities touching the file.</param>
/// <param name="DefectFixCommits">Commits whose message matched a defect pattern.</param>
public sealed record FileHistory(
    string Path,
    int CommitCount,
    int DistinctAuthors,
    int DefectFixCommits)
{
    /// <summary>
    /// The fraction of this file's commits that were defect fixes. A file whose changes are
    /// usually fixes is a file that usually needs fixing again.
    /// </summary>
    public double DefectRatio => CommitCount == 0 ? 0 : (double)DefectFixCommits / CommitCount;

    /// <summary>History for a file with no recorded commits, used for newly added files.</summary>
    /// <param name="path">The file path.</param>
    /// <returns>An empty history.</returns>
    public static FileHistory Empty(string path) => new(path, 0, 0, 0);
}
