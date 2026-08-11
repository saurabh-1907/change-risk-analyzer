using ChangeRiskAnalyzer.Configuration;
using ChangeRiskAnalyzer.Git;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Xunit;

namespace ChangeRiskAnalyzer.Tests;

/// <summary>
/// Tests the diff and history reader against real commits in a throwaway repository.
/// </summary>
public sealed class GitRepositoryReaderTests
{
    private static GitRepositoryReader Open(string path, Action<AnalyzerOptions>? customise = null)
    {
        var options = new AnalyzerOptions();
        customise?.Invoke(options);

        return new GitRepositoryReader(
            path,
            Options.Create(options),
            NullLogger<GitRepositoryReader>.Instance);
    }

    [Fact]
    public void ReadChanges_ForTheRootCommit_ReportsEveryFileAsAdded()
    {
        using var repo = new TempGitRepository();
        repo.Commit("src/Calculator.cs", "public class Calculator { }", "feat: add calculator");

        using GitRepositoryReader reader = Open(repo.Path);
        ChangeSet changes = reader.ReadChanges(null, null);

        ChangedFile file = Assert.Single(changes.Files);
        Assert.Equal("src/Calculator.cs", file.Path);
        Assert.Equal(ChangeKind.Added, file.Kind);
        Assert.True(file.LinesAdded > 0);
    }

    [Fact]
    public void ReadChanges_ForAModification_ReportsAddedAndDeletedLines()
    {
        using var repo = new TempGitRepository();
        repo.Commit("src/Calculator.cs", "line1\nline2\nline3\n", "feat: initial");
        repo.Commit("src/Calculator.cs", "line1\nCHANGED\nline3\nline4\n", "feat: extend");

        using GitRepositoryReader reader = Open(repo.Path);
        ChangeSet changes = reader.ReadChanges(null, null);

        ChangedFile file = Assert.Single(changes.Files);
        Assert.Equal(ChangeKind.Modified, file.Kind);
        Assert.True(file.LinesAdded >= 2);
        Assert.True(file.LinesDeleted >= 1);
        Assert.NotEmpty(file.Hunks);
    }

    [Fact]
    public void ReadChanges_ProducesAUnifiedDiffTheLlmPassCanConsume()
    {
        using var repo = new TempGitRepository();
        repo.Commit("src/A.cs", "original\n", "feat: initial");
        repo.Commit("src/A.cs", "modified\n", "fix: change it");

        using GitRepositoryReader reader = Open(repo.Path);
        ChangeSet changes = reader.ReadChanges(null, null);

        Assert.Contains("@@", changes.UnifiedDiff, StringComparison.Ordinal);
        Assert.Contains("modified", changes.UnifiedDiff, StringComparison.Ordinal);
    }

    [Fact]
    public void ReadChanges_BetweenTwoNamedRevisions_SpansEveryCommitInThatRange()
    {
        using var repo = new TempGitRepository();
        var first = repo.Commit("a.cs", "1\n", "feat: a");
        repo.Commit("b.cs", "2\n", "feat: b");
        var third = repo.Commit("c.cs", "3\n", "feat: c");

        using GitRepositoryReader reader = Open(repo.Path);
        ChangeSet changes = reader.ReadChanges(first.Sha, third.Sha);

        Assert.Equal(2, changes.Files.Count);
        Assert.Contains(changes.Files, f => f.Path == "b.cs");
        Assert.Contains(changes.Files, f => f.Path == "c.cs");
    }

    [Fact]
    public void ReadChanges_ForADeletion_ReportsItAsDeleted()
    {
        using var repo = new TempGitRepository();
        repo.Commit("gone.cs", "content\n", "feat: add");
        repo.Delete("gone.cs", "chore: remove");

        using GitRepositoryReader reader = Open(repo.Path);
        ChangeSet changes = reader.ReadChanges(null, null);

        Assert.Equal(ChangeKind.Deleted, Assert.Single(changes.Files).Kind);
    }

    [Fact]
    public void ReadHistory_CountsCommitsTouchingTheFile()
    {
        using var repo = new TempGitRepository();
        repo.Commit("src/Hot.cs", "v1\n", "feat: one");
        repo.Commit("src/Hot.cs", "v2\n", "feat: two");
        repo.Commit("src/Hot.cs", "v3\n", "feat: three");
        repo.Commit("src/Cold.cs", "v1\n", "feat: cold");

        using GitRepositoryReader reader = Open(repo.Path);
        var history = reader.ReadHistory(["src/Hot.cs", "src/Cold.cs"]);

        Assert.Equal(3, history["src/Hot.cs"].CommitCount);
        Assert.Equal(1, history["src/Cold.cs"].CommitCount);
    }

    [Fact]
    public void ReadHistory_CountsDistinctAuthorsByEmail()
    {
        using var repo = new TempGitRepository();
        repo.Commit("src/Shared.cs", "v1\n", "feat: one", "alice@example.com");
        repo.Commit("src/Shared.cs", "v2\n", "feat: two", "bob@example.com");

        // The same person committing twice must not read as two owners.
        repo.Commit("src/Shared.cs", "v3\n", "feat: three", "alice@example.com");

        using GitRepositoryReader reader = Open(repo.Path);
        var history = reader.ReadHistory(["src/Shared.cs"]);

        Assert.Equal(2, history["src/Shared.cs"].DistinctAuthors);
        Assert.Equal(3, history["src/Shared.cs"].CommitCount);
    }

    [Theory]
    [InlineData("fix: null reference in parser")]
    [InlineData("Fixed the broken thing")]
    [InlineData("hotfix for production")]
    [InlineData("bug: off by one")]
    [InlineData("revert bad change")]
    public void ReadHistory_RecognisesDefectFixCommitMessages(string message)
    {
        using var repo = new TempGitRepository();
        repo.Commit("src/Buggy.cs", "v1\n", "feat: add");
        repo.Commit("src/Buggy.cs", "v2\n", message);

        using GitRepositoryReader reader = Open(repo.Path);
        var history = reader.ReadHistory(["src/Buggy.cs"]);

        Assert.Equal(1, history["src/Buggy.cs"].DefectFixCommits);
        Assert.Equal(0.5, history["src/Buggy.cs"].DefectRatio);
    }

    [Theory]
    [InlineData("feat: add a new endpoint")]
    [InlineData("docs: update the readme")]
    [InlineData("refactor: extract a method")]
    [InlineData("chore: bump dependencies")]
    public void ReadHistory_DoesNotTreatOrdinaryCommitsAsDefectFixes(string message)
    {
        using var repo = new TempGitRepository();
        repo.Commit("src/Fine.cs", "v1\n", "feat: add");
        repo.Commit("src/Fine.cs", "v2\n", message);

        using GitRepositoryReader reader = Open(repo.Path);
        var history = reader.ReadHistory(["src/Fine.cs"]);

        Assert.Equal(0, history["src/Fine.cs"].DefectFixCommits);
    }

    [Fact]
    public void ReadHistory_ForAnUnknownPath_ReturnsAnEmptyRecordRatherThanThrowing()
    {
        using var repo = new TempGitRepository();
        repo.Commit("a.cs", "1\n", "feat: a");

        using GitRepositoryReader reader = Open(repo.Path);
        var history = reader.ReadHistory(["never/existed.cs"]);

        Assert.Equal(0, history["never/existed.cs"].CommitCount);
        Assert.Equal(0, history["never/existed.cs"].DefectRatio);
    }

    [Fact]
    public void ReadHistory_HonoursTheConfiguredHistoryWindow()
    {
        using var repo = new TempGitRepository();
        for (int i = 0; i < 6; i++)
        {
            repo.Commit("src/Hot.cs", $"v{i}\n", $"feat: change {i}");
        }

        using GitRepositoryReader reader = Open(repo.Path, o => o.Risk.HistoryCommits = 3);
        var history = reader.ReadHistory(["src/Hot.cs"]);

        Assert.Equal(3, history["src/Hot.cs"].CommitCount);
    }

    [Fact]
    public void OpeningAPathOutsideAnyRepository_FailsWithAClearMessage()
    {
        string empty = Path.Combine(Path.GetTempPath(), "cra-not-a-repo-" + Guid.NewGuid().ToString("n")[..8]);
        Directory.CreateDirectory(empty);

        try
        {
            var ex = Assert.Throws<InvalidOperationException>(() => Open(empty));
            Assert.Contains("not inside a Git repository", ex.Message, StringComparison.Ordinal);
        }
        finally
        {
            Directory.Delete(empty, recursive: true);
        }
    }

    [Fact]
    public void ParseHunks_ReadsNewFileLineRangesFromAUnifiedDiff()
    {
        const string patch = """
            @@ -1,3 +1,4 @@
             context
            +added
            @@ -20,2 +25,7 @@
             more
            """;

        var hunks = GitRepositoryReader.ParseHunks(patch);

        Assert.Equal(2, hunks.Count);
        Assert.Equal(1, hunks[0].StartLine);
        Assert.Equal(4, hunks[0].LineCount);
        Assert.Equal(25, hunks[1].StartLine);
        Assert.Equal(7, hunks[1].LineCount);
    }

    [Fact]
    public void ParseHunks_TreatsAnOmittedCountAsASingleLine()
    {
        var hunks = GitRepositoryReader.ParseHunks("@@ -5 +7 @@\n context\n");

        Assert.Equal(7, Assert.Single(hunks).StartLine);
        Assert.Equal(1, hunks[0].LineCount);
    }

    [Fact]
    public void ParseHunks_ForAnEmptyPatch_ReturnsNothing() =>
        Assert.Empty(GitRepositoryReader.ParseHunks(string.Empty));
}
