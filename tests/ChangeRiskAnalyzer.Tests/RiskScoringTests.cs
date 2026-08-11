using ChangeRiskAnalyzer.Configuration;
using ChangeRiskAnalyzer.Git;
using ChangeRiskAnalyzer.Impact;
using ChangeRiskAnalyzer.Risk;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Xunit;

namespace ChangeRiskAnalyzer.Tests;

/// <summary>
/// Tests risk scoring against real repository history, and the scoring arithmetic directly.
/// </summary>
public sealed class RiskScoringTests
{
    private static RiskScorer CreateScorer(Action<RiskOptions>? customise = null)
    {
        var options = new AnalyzerOptions();
        customise?.Invoke(options.Risk);
        return new RiskScorer(Options.Create(options), NullLogger<RiskScorer>.Instance);
    }

    private static RoslynDependencyGraph BuildGraph(string root) =>
        RoslynDependencyGraph.Build(root, new ImpactOptions(), NullLogger.Instance);

    private static GitRepositoryReader OpenReader(string path) => new(
        path,
        Options.Create(new AnalyzerOptions()),
        NullLogger<GitRepositoryReader>.Instance);

    [Fact]
    public void AFileWithHeavyChurnAndManyFixesScoresHigherThanAQuietOne()
    {
        using var repo = new TempGitRepository();

        // A file that keeps breaking: many commits, many authors, mostly fixes.
        for (int i = 0; i < 10; i++)
        {
            repo.Commit(
                "src/Volatile.cs",
                $"public class Volatile {{ int v = {i}; }}\n",
                i % 2 == 0 ? $"fix: bug number {i}" : $"hotfix: regression {i}",
                $"dev{i % 4}@example.com");
        }

        // A file touched once, by one person, never as a fix.
        repo.Commit("src/Stable.cs", "public class Stable { }\n", "feat: add stable helper");

        // Now change both.
        repo.Commit("src/Volatile.cs", "public class Volatile { int v = 99; }\n", "feat: change it");
        repo.Commit("src/Stable.cs", "public class Stable { int s = 1; }\n", "feat: change it too");

        using GitRepositoryReader reader = OpenReader(repo.Path);
        ChangeSet changes = reader.ReadChanges(
            reader.ReadChanges(null, null).FromRef,
            null);

        var history = reader.ReadHistory(["src/Volatile.cs", "src/Stable.cs"]);
        RoslynDependencyGraph graph = BuildGraph(repo.Path);

        var allFiles = new ChangeSet(
            [
                new ChangedFile("src/Volatile.cs", null, ChangeKind.Modified, 1, 1, [new Hunk(1, 1)]),
                new ChangedFile("src/Stable.cs", null, ChangeKind.Modified, 1, 1, [new Hunk(1, 1)]),
            ],
            changes.FromRef,
            changes.ToRef,
            changes.UnifiedDiff);

        var risks = CreateScorer().Score(allFiles, history, graph, CoverageMap.Empty, 5);

        FileRisk volatileRisk = risks.Single(r => r.Path == "src/Volatile.cs");
        FileRisk stableRisk = risks.Single(r => r.Path == "src/Stable.cs");

        Assert.True(
            volatileRisk.Score > stableRisk.Score,
            $"The churned, frequently-fixed file scored {volatileRisk.Score} but the quiet one scored {stableRisk.Score}.");
    }

    [Fact]
    public void RisksAreReturnedHighestFirst()
    {
        using var repo = new TempGitRepository();
        repo.Commit("src/A.cs", "class A { }\n", "feat: a");
        for (int i = 0; i < 5; i++)
        {
            repo.Commit("src/B.cs", $"class B {{ int x = {i}; }}\n", $"fix: bug {i}");
        }

        using GitRepositoryReader reader = OpenReader(repo.Path);
        var history = reader.ReadHistory(["src/A.cs", "src/B.cs"]);

        var changes = new ChangeSet(
            [
                new ChangedFile("src/A.cs", null, ChangeKind.Modified, 1, 0, [new Hunk(1, 1)]),
                new ChangedFile("src/B.cs", null, ChangeKind.Modified, 300, 200, [new Hunk(1, 300)]),
            ],
            "a", "b", string.Empty);

        var risks = CreateScorer().Score(changes, history, BuildGraph(repo.Path), CoverageMap.Empty, 5);

        Assert.True(risks[0].Score >= risks[^1].Score);
    }

    [Fact]
    public void EveryScoreCarriesAHumanReadableJustification()
    {
        using var repo = new TempGitRepository();
        repo.Commit("src/A.cs", "class A { }\n", "feat: a");

        using GitRepositoryReader reader = OpenReader(repo.Path);
        var history = reader.ReadHistory(["src/A.cs"]);

        var changes = new ChangeSet(
            [new ChangedFile("src/A.cs", null, ChangeKind.Modified, 50, 10, [new Hunk(1, 50)])],
            "a", "b", string.Empty);

        var risks = CreateScorer().Score(changes, history, BuildGraph(repo.Path), CoverageMap.Empty, 5);

        FileRisk risk = Assert.Single(risks);
        Assert.False(string.IsNullOrWhiteSpace(risk.Justification));
        Assert.Equal(6, risk.Factors.Count);
    }

    [Fact]
    public void MissingCoverageDataExcludesTheFactorRatherThanScoringItZero()
    {
        using var repo = new TempGitRepository();
        repo.Commit("src/A.cs", "class A { }\n", "feat: a");

        using GitRepositoryReader reader = OpenReader(repo.Path);
        var history = reader.ReadHistory(["src/A.cs"]);

        var changes = new ChangeSet(
            [new ChangedFile("src/A.cs", null, ChangeKind.Modified, 1, 0, [new Hunk(1, 1)])],
            "a", "b", string.Empty);

        var risks = CreateScorer().Score(changes, history, BuildGraph(repo.Path), CoverageMap.Empty, 5);

        RiskFactor coverage = Assert.Single(risks[0].Factors, f => f.Name == "Test coverage");

        // "We have no data" and "nothing is covered" call for different responses from a release
        // manager. Collapsing them would make every score in an uninstrumented repo look alarming.
        Assert.False(coverage.Available);
        Assert.Contains("No coverage report", coverage.Explanation, StringComparison.Ordinal);
    }

    [Fact]
    public void AZeroWeightRemovesAFactorsInfluenceButKeepsItsExplanation()
    {
        var factors = new List<RiskFactor>
        {
            new("Churn", 100, 0, "disabled but still explained"),
            new("Diff size", 50, 1.0, "half"),
        };

        Assert.Equal(50, RiskScorer.Combine(factors));
    }

    [Fact]
    public void UnavailableFactorsAreExcludedFromTheWeightedMean()
    {
        var factors = new List<RiskFactor>
        {
            new("Coverage", 0, 5.0, "no data", Available: false),
            new("Diff size", 80, 1.0, "large"),
        };

        // If the unavailable factor counted as zero, its weight of 5 would drag this to about 13.
        Assert.Equal(80, RiskScorer.Combine(factors));
    }

    [Fact]
    public void AScoreWithNoComputableFactorsIsZeroRatherThanAnError()
    {
        var factors = new List<RiskFactor>
        {
            new("Coverage", 0, 1.0, "no data", Available: false),
        };

        Assert.Equal(0, RiskScorer.Combine(factors));
    }

    [Theory]
    [InlineData(0, 25, 0)]
    [InlineData(25, 25, 100)]
    [InlineData(50, 25, 100)]
    [InlineData(5, 25, 20)]
    public void ScalingSaturatesAtTheConfiguredCeiling(double value, double saturation, double expected) =>
        Assert.Equal(expected, RiskScorer.Scale(value, saturation), precision: 3);

    [Fact]
    public void ScalingAgainstAZeroSaturationDoesNotDivideByZero() =>
        Assert.Equal(0, RiskScorer.Scale(10, 0));

    [Fact]
    public void ThresholdsBandTheScoreIntoLevels()
    {
        using var repo = new TempGitRepository();
        repo.Commit("src/A.cs", "class A { }\n", "feat: a");

        using GitRepositoryReader reader = OpenReader(repo.Path);
        var history = reader.ReadHistory(["src/A.cs"]);

        var changes = new ChangeSet(
            [new ChangedFile("src/A.cs", null, ChangeKind.Modified, 400, 400, [new Hunk(1, 400)])],
            "a", "b", string.Empty);

        // Force everything through the diff-size factor so the band is predictable.
        var risks = CreateScorer(o =>
        {
            o.ChurnWeight = 0;
            o.AuthorSpreadWeight = 0;
            o.DefectDensityWeight = 0;
            o.BlastRadiusWeight = 0;
            o.CoverageWeight = 0;
            o.DiffSizeWeight = 1;
        }).Score(changes, history, BuildGraph(repo.Path), CoverageMap.Empty, 5);

        Assert.Equal(100, risks[0].Score);
        Assert.Equal(RiskLevel.High, risks[0].Level);
    }
}
