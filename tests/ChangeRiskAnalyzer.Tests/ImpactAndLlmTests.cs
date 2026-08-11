using ChangeRiskAnalyzer.Configuration;
using ChangeRiskAnalyzer.Git;
using ChangeRiskAnalyzer.Impact;
using ChangeRiskAnalyzer.Llm;
using ChangeRiskAnalyzer.Reporting;
using ChangeRiskAnalyzer.Risk;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Xunit;

namespace ChangeRiskAnalyzer.Tests;

/// <summary>
/// Tests the dependency graph, test selection, LLM response handling and report rendering.
/// </summary>
public sealed class ImpactAndLlmTests
{
    private static TestImpactMapper CreateMapper() =>
        new(Options.Create(new AnalyzerOptions()), NullLogger<TestImpactMapper>.Instance);

    private static RoslynDependencyGraph BuildGraph(string root) =>
        RoslynDependencyGraph.Build(root, new ImpactOptions(), NullLogger.Instance);

    private static ChangeSet Changes(params ChangedFile[] files) =>
        new(files, "base", "head", string.Empty);

    // ---------------------------------------------------------------------
    // Dependency graph and test selection.
    // ---------------------------------------------------------------------

    [Fact]
    public void ATestThatDirectlyReferencesAChangedTypeIsSelected()
    {
        using var repo = new TempGitRepository();
        repo.WriteFile("src/Calculator.cs", "namespace App; public class Calculator { public int Add(int a, int b) => a + b; }");
        repo.WriteFile("tests/CalculatorTests.cs", "namespace App.Tests; public class CalculatorTests { void T() { var c = new Calculator(); } }");
        repo.WriteFile("src/Unrelated.cs", "namespace App; public class Unrelated { }");

        RoslynDependencyGraph graph = BuildGraph(repo.Path);
        ImpactResult result = CreateMapper().Map(
            Changes(new ChangedFile("src/Calculator.cs", null, ChangeKind.Modified, 1, 0, [new Hunk(1, 1)])),
            graph,
            CoverageMap.Empty);

        Assert.Contains(result.Suites, s => s.Suite.Contains("CalculatorTests", StringComparison.Ordinal));
    }

    [Fact]
    public void ATestReachedOnlyTransitivelyIsStillSelected()
    {
        using var repo = new TempGitRepository();
        repo.WriteFile("src/Engine.cs", "namespace App; public class Engine { }");
        repo.WriteFile("src/Service.cs", "namespace App; public class Service { Engine _e = new Engine(); }");
        repo.WriteFile("tests/ServiceTests.cs", "namespace App.Tests; public class ServiceTests { void T() { var s = new Service(); } }");

        RoslynDependencyGraph graph = BuildGraph(repo.Path);
        ImpactResult result = CreateMapper().Map(
            Changes(new ChangedFile("src/Engine.cs", null, ChangeKind.Modified, 1, 0, [new Hunk(1, 1)])),
            graph,
            CoverageMap.Empty);

        // Engine -> Service -> ServiceTests. Only the transitive walk finds this.
        Assert.Contains(result.Suites, s => s.Suite.Contains("ServiceTests", StringComparison.Ordinal));
    }

    [Fact]
    public void AnUnrelatedTestIsNotSelected()
    {
        using var repo = new TempGitRepository();
        repo.WriteFile("src/Calculator.cs", "namespace App; public class Calculator { }");
        repo.WriteFile("src/Parser.cs", "namespace App; public class Parser { }");
        repo.WriteFile("tests/ParserTests.cs", "namespace App.Tests; public class ParserTests { void T() { var p = new Parser(); } }");

        RoslynDependencyGraph graph = BuildGraph(repo.Path);
        ImpactResult result = CreateMapper().Map(
            Changes(new ChangedFile("src/Calculator.cs", null, ChangeKind.Modified, 1, 0, [new Hunk(1, 1)])),
            graph,
            CoverageMap.Empty);

        // Selecting a random subset is the dangerous failure mode this whole tool exists to avoid,
        // but so is selecting everything: a suite that always runs is not a selected suite.
        Assert.DoesNotContain(result.Suites, s => s.Suite.Contains("ParserTests", StringComparison.Ordinal));
    }

    [Fact]
    public void AChangedTestFileIsItsOwnImpact()
    {
        using var repo = new TempGitRepository();
        repo.WriteFile("tests/SomeTests.cs", "namespace App.Tests; public class SomeTests { }");

        ImpactResult result = CreateMapper().Map(
            Changes(new ChangedFile("tests/SomeTests.cs", null, ChangeKind.Modified, 1, 0, [new Hunk(1, 1)])),
            BuildGraph(repo.Path),
            CoverageMap.Empty);

        Assert.Equal(ImpactSignal.DirectlyChanged, Assert.Single(result.Suites).Signal);
    }

    [Fact]
    public void ANonCSharpChangeIsReportedAsUnmappedRatherThanIgnored()
    {
        using var repo = new TempGitRepository();
        repo.WriteFile("src/App.cs", "namespace App; public class App { }");

        ImpactResult result = CreateMapper().Map(
            Changes(new ChangedFile("config/appsettings.json", null, ChangeKind.Modified, 3, 1, [new Hunk(1, 3)])),
            BuildGraph(repo.Path),
            CoverageMap.Empty);

        // Silently dropping this would be the worst outcome: a config change can alter behaviour
        // without touching a single type, and the release manager needs to know it went unmapped.
        UnmappedChange unmapped = Assert.Single(result.Unmapped);
        Assert.Equal("config/appsettings.json", unmapped.Path);
        Assert.Contains("Not a C# file", unmapped.Reason, StringComparison.Ordinal);
    }

    [Fact]
    public void AChangeWithNoCoveringTestIsReportedAsUnmapped()
    {
        using var repo = new TempGitRepository();
        repo.WriteFile("src/Lonely.cs", "namespace App; public class Lonely { }");

        ImpactResult result = CreateMapper().Map(
            Changes(new ChangedFile("src/Lonely.cs", null, ChangeKind.Modified, 1, 0, [new Hunk(1, 1)])),
            BuildGraph(repo.Path),
            CoverageMap.Empty);

        Assert.Contains(result.Unmapped, u => u.Path == "src/Lonely.cs");
    }

    [Fact]
    public void EverySelectedSuiteExplainsWhyItWasSelected()
    {
        using var repo = new TempGitRepository();
        repo.WriteFile("src/Calculator.cs", "namespace App; public class Calculator { }");
        repo.WriteFile("tests/CalculatorTests.cs", "namespace App.Tests; public class CalculatorTests { void T() { var c = new Calculator(); } }");

        ImpactResult result = CreateMapper().Map(
            Changes(new ChangedFile("src/Calculator.cs", null, ChangeKind.Modified, 1, 0, [new Hunk(1, 1)])),
            BuildGraph(repo.Path),
            CoverageMap.Empty);

        Assert.All(result.Suites, s => Assert.False(string.IsNullOrWhiteSpace(s.Reason)));
    }

    [Theory]
    [InlineData("tests/FooTests.cs", true)]
    [InlineData("test/BarTest.cs", true)]
    [InlineData("src/BazSpec.cs", true)]
    [InlineData("src/Calculator.cs", false)]
    [InlineData("src/Contest.cs", false)]
    public void TestFileDetectionMatchesNamesAndDirectories(string path, bool expected) =>
        Assert.Equal(expected, RoslynDependencyGraph.LooksLikeTestFile(path, new ImpactOptions()));

    [Fact]
    public void BinAndObjDirectoriesAreExcludedFromTheGraph()
    {
        using var repo = new TempGitRepository();
        repo.WriteFile("src/Real.cs", "namespace App; public class Real { }");
        repo.WriteFile("src/bin/Debug/Generated.cs", "namespace App; public class Generated { }");

        RoslynDependencyGraph graph = BuildGraph(repo.Path);

        Assert.Contains(graph.AllTypes, t => t.Name == "Real");
        Assert.DoesNotContain(graph.AllTypes, t => t.Name == "Generated");
    }

    // ---------------------------------------------------------------------
    // LLM response handling.
    // ---------------------------------------------------------------------

    [Fact]
    public async Task TheDisabledClientReturnsAnEmptyAnalysisRatherThanThrowing()
    {
        LlmAnalysis analysis = await new NullLlmClient().AnalyseAsync("diff", []);

        Assert.False(analysis.HasContent);
        Assert.Empty(analysis.RiskyPatterns);
    }

    [Fact]
    public void AWellFormedModelResponseIsParsed()
    {
        const string response = """
            {
              "summary": "Adds retry handling to the payment client.",
              "riskyPatterns": [
                { "file": "src/Pay.cs", "pattern": "swallowed exception", "detail": "catch block is empty" }
              ],
              "suggestedTests": [
                { "name": "RetriesOnTimeout", "rationale": "new retry path", "nunitCode": "[Test] public void T() { }" }
              ]
            }
            """;

        LlmAnalysis analysis = LlmClient.ParseResponse(response);

        Assert.Equal("Adds retry handling to the payment client.", analysis.Summary);
        Assert.Equal("swallowed exception", Assert.Single(analysis.RiskyPatterns).Pattern);
        Assert.Equal("RetriesOnTimeout", Assert.Single(analysis.SuggestedTests).Name);
    }

    [Fact]
    public void JsonWrappedInAMarkdownFenceIsStillParsed()
    {
        // Models add fences and preambles despite being told not to. Locating the outermost braces
        // is more robust than trusting the instruction.
        const string response = """
            Here is the analysis you asked for:

            ```json
            { "summary": "A small refactor.", "riskyPatterns": [], "suggestedTests": [] }
            ```
            """;

        Assert.Equal("A small refactor.", LlmClient.ParseResponse(response).Summary);
    }

    [Theory]
    [InlineData("")]
    [InlineData("I'm sorry, I can't help with that.")]
    [InlineData("{ this is not valid json")]
    public void AnUnusableModelResponseDegradesToAnEmptyAnalysis(string response) =>
        Assert.False(LlmClient.ParseResponse(response).HasContent);

    // ---------------------------------------------------------------------
    // Report rendering.
    // ---------------------------------------------------------------------

    private static AnalysisReport SampleReport(LlmAnalysis? llm = null) => AnalysisReport.Create(
        "/repo",
        Changes(new ChangedFile("src/A.cs", null, ChangeKind.Modified, 10, 2, [new Hunk(1, 10)])),
        [
            new FileRisk("src/A.cs", 82, RiskLevel.High,
                [new RiskFactor("Churn", 90, 1.0, "It changed in 20 of the last 200 commits.")]),
        ],
        new ImpactResult(
            [new SelectedSuite("tests/ATests.cs", "ATests references A", ImpactSignal.Static)],
            [new UnmappedChange("config/app.json", "Not a C# file")],
            CoverageAvailable: false),
        llm ?? LlmAnalysis.Disabled,
        "disabled");

    [Fact]
    public void TheMarkdownReportContainsTheRiskTableSelectionAndUnmappedSections()
    {
        string markdown = ReportRenderer.ToMarkdown(SampleReport());

        Assert.Contains("## Change risk analysis", markdown, StringComparison.Ordinal);
        Assert.Contains("src/A.cs", markdown, StringComparison.Ordinal);
        Assert.Contains("82", markdown, StringComparison.Ordinal);
        Assert.Contains("Recommended test subset", markdown, StringComparison.Ordinal);
        Assert.Contains("tests/ATests.cs", markdown, StringComparison.Ordinal);
        Assert.Contains("Could not be mapped", markdown, StringComparison.Ordinal);
    }

    [Fact]
    public void TheMarkdownReportWarnsWhenNoCoverageDataWasAvailable() =>
        Assert.Contains(
            "No coverage report was found",
            ReportRenderer.ToMarkdown(SampleReport()),
            StringComparison.Ordinal);

    [Fact]
    public void LlmFindingsAreOmittedEntirelyWhenThePassDidNotRun() =>
        Assert.DoesNotContain("### LLM findings", ReportRenderer.ToMarkdown(SampleReport()), StringComparison.Ordinal);

    [Fact]
    public void LlmFindingsAppearWhenThePassProducedSomething()
    {
        var llm = new LlmAnalysis(
            "Adds a retry.",
            [new RiskyPattern("src/A.cs", "swallowed exception", "empty catch")],
            []);

        string markdown = ReportRenderer.ToMarkdown(SampleReport(llm));

        Assert.Contains("### LLM findings", markdown, StringComparison.Ordinal);
        Assert.Contains("swallowed exception", markdown, StringComparison.Ordinal);
    }

    [Fact]
    public void TheJsonReportRoundTripsTheScoresForMachineConsumption()
    {
        string json = ReportRenderer.ToJson(SampleReport());

        Assert.Contains("\"Score\": 82", json, StringComparison.Ordinal);
        Assert.Contains("\"High\"", json, StringComparison.Ordinal);
    }

    [Fact]
    public void MaxRiskScoreDrivesTheFailOnRiskGate() =>
        Assert.Equal(82, SampleReport().MaxRiskScore);
}
