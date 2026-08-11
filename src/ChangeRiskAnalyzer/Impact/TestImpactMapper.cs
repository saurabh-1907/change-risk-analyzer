using ChangeRiskAnalyzer.Configuration;
using ChangeRiskAnalyzer.Git;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace ChangeRiskAnalyzer.Impact;

/// <summary>Why a test suite was selected.</summary>
/// <param name="Suite">The test file or class selected.</param>
/// <param name="Reason">A human-readable justification.</param>
/// <param name="Signal">Which pass selected it.</param>
public sealed record SelectedSuite(string Suite, string Reason, ImpactSignal Signal);

/// <summary>Which analysis selected a suite.</summary>
public enum ImpactSignal
{
    /// <summary>The Roslyn type-dependency walk.</summary>
    Static = 0,

    /// <summary>Coverage data.</summary>
    Coverage = 1,

    /// <summary>The changed file is itself a test.</summary>
    DirectlyChanged = 2,
}

/// <summary>A change the tool could not map to any test.</summary>
/// <param name="Path">The changed file.</param>
/// <param name="Reason">Why it could not be mapped.</param>
public sealed record UnmappedChange(string Path, string Reason);

/// <summary>The result of test impact analysis.</summary>
/// <param name="Suites">The minimal set of suites covering the change.</param>
/// <param name="Unmapped">Changes that could not be mapped, and why.</param>
/// <param name="CoverageAvailable">Whether coverage data contributed.</param>
public sealed record ImpactResult(
    IReadOnlyList<SelectedSuite> Suites,
    IReadOnlyList<UnmappedChange> Unmapped,
    bool CoverageAvailable);

/// <summary>
/// Selects the test suites that exercise a change, by combining a static pass with a
/// coverage-derived one.
/// </summary>
public sealed class TestImpactMapper
{
    private readonly ImpactOptions _options;
    private readonly ILogger<TestImpactMapper> _logger;

    /// <summary>Initialises the mapper.</summary>
    /// <param name="options">Bound analyzer options.</param>
    /// <param name="logger">Logger.</param>
    public TestImpactMapper(IOptions<AnalyzerOptions> options, ILogger<TestImpactMapper> logger)
    {
        ArgumentNullException.ThrowIfNull(options);
        _options = options.Value.Impact;
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
    }

    /// <summary>Maps a change set to the suites that should run.</summary>
    /// <param name="changes">The change set.</param>
    /// <param name="graph">The type dependency graph.</param>
    /// <param name="coverage">Coverage data, possibly empty.</param>
    /// <returns>The selected suites and the unmapped remainder.</returns>
    public ImpactResult Map(ChangeSet changes, RoslynDependencyGraph graph, CoverageMap coverage)
    {
        ArgumentNullException.ThrowIfNull(changes);
        ArgumentNullException.ThrowIfNull(graph);
        ArgumentNullException.ThrowIfNull(coverage);

        var selected = new Dictionary<string, SelectedSuite>(StringComparer.OrdinalIgnoreCase);
        var unmapped = new List<UnmappedChange>();

        foreach (ChangedFile file in changes.Files)
        {
            if (file.Kind == ChangeKind.Deleted)
            {
                // A deleted file has no lines to cover and no types to walk from. Its dependents
                // will fail to compile, which is a stronger signal than any test selection.
                unmapped.Add(new UnmappedChange(file.Path, "File was deleted; compilation will surface any dependents."));
                continue;
            }

            if (!file.IsCSharp)
            {
                unmapped.Add(new UnmappedChange(
                    file.Path,
                    "Not a C# file, so the static pass cannot reason about it. Config, scripts and " +
                    "assets can change behaviour without changing any type."));
                continue;
            }

            bool mapped = false;

            // A changed test file is its own impact.
            if (RoslynDependencyGraph.LooksLikeTestFile(file.Path, _options))
            {
                Add(selected, new SelectedSuite(
                    file.Path,
                    "The test file itself changed.",
                    ImpactSignal.DirectlyChanged));
                continue;
            }

            // Static pass: walk from the types this file declares to the test types that
            // transitively reference them.
            IReadOnlyCollection<string> declaredTypes = graph.TypesIn(file.Path);
            if (declaredTypes.Count > 0)
            {
                IReadOnlySet<string> dependents = graph.TransitiveDependents(declaredTypes, _options.MaxTransitiveDepth);
                TypeNode[] testDependents = graph.Resolve(dependents).Where(t => t.IsTestType).ToArray();

                foreach (TypeNode test in testDependents)
                {
                    Add(selected, new SelectedSuite(
                        test.FilePath,
                        $"{test.Name} transitively references {string.Join(", ", declaredTypes.Take(3))}"
                        + (declaredTypes.Count > 3 ? $" (+{declaredTypes.Count - 3} more)" : string.Empty),
                        ImpactSignal.Static));
                    mapped = true;
                }
            }

            // Coverage pass: catches reflection and DI wiring the static walk cannot see.
            if (coverage.HasData)
            {
                double? fraction = coverage.CoveredFraction(file.Path, file.Hunks.SelectMany(h => h.Lines));
                if (fraction is > 0)
                {
                    Add(selected, new SelectedSuite(
                        file.Path,
                        $"{fraction.Value:P0} of the changed lines are executed by the existing suite "
                        + "(from coverage data, which sees reflection and DI the static pass cannot).",
                        ImpactSignal.Coverage));
                    mapped = true;
                }
            }

            if (!mapped)
            {
                unmapped.Add(new UnmappedChange(
                    file.Path,
                    declaredTypes.Count == 0
                        ? "No type declarations were found, so there was nothing to walk the graph from."
                        : "No test type references these types, and no coverage data records them as "
                          + "executed. This change may genuinely be untested."));
            }
        }

        _logger.LogInformation(
            "Impact analysis selected {Suites} suite(s); {Unmapped} change(s) could not be mapped",
            selected.Count,
            unmapped.Count);

        return new ImpactResult(
            selected.Values.OrderBy(s => s.Suite, StringComparer.Ordinal).ToArray(),
            unmapped,
            coverage.HasData);
    }

    private static void Add(Dictionary<string, SelectedSuite> selected, SelectedSuite suite)
    {
        // First reason wins. Static selection is recorded before coverage, so a suite selected by
        // both is explained by the more specific of the two.
        selected.TryAdd(suite.Suite, suite);
    }
}
