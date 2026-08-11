using System.Globalization;
using ChangeRiskAnalyzer.Configuration;
using ChangeRiskAnalyzer.Git;
using ChangeRiskAnalyzer.Impact;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace ChangeRiskAnalyzer.Risk;

/// <summary>One weighted contribution to a file's risk score.</summary>
/// <param name="Name">The factor's name.</param>
/// <param name="Score">Its 0-100 sub-score.</param>
/// <param name="Weight">Its configured weight.</param>
/// <param name="Explanation">Why it scored what it did, in plain English.</param>
/// <param name="Available">
/// Whether the factor could be computed at all. An unavailable factor is excluded from the
/// weighted mean rather than counted as zero.
/// </param>
public sealed record RiskFactor(
    string Name,
    double Score,
    double Weight,
    string Explanation,
    bool Available = true)
{
    /// <summary>This factor's weighted contribution.</summary>
    public double WeightedScore => Score * Weight;
}

/// <summary>How risky a change is judged to be.</summary>
public enum RiskLevel
{
    /// <summary>Below the medium threshold.</summary>
    Low = 0,

    /// <summary>At or above the medium threshold.</summary>
    Medium = 1,

    /// <summary>At or above the high threshold.</summary>
    High = 2,
}

/// <summary>The risk assessment for one changed file.</summary>
/// <param name="Path">Repository-relative path.</param>
/// <param name="Score">The overall 0-100 score.</param>
/// <param name="Level">The banded level.</param>
/// <param name="Factors">Every factor, including unavailable ones.</param>
public sealed record FileRisk(string Path, int Score, RiskLevel Level, IReadOnlyList<RiskFactor> Factors)
{
    /// <summary>
    /// A one-line justification naming the factors that actually drove the score.
    /// </summary>
    /// <remarks>
    /// A score with no explanation is not actionable — a release manager cannot act on "73". This
    /// names the two or three factors that dominated, so the number can be argued with.
    /// </remarks>
    public string Justification
    {
        get
        {
            RiskFactor[] drivers = Factors
                .Where(f => f.Available && f.Weight > 0 && f.Score > 0)
                .OrderByDescending(f => f.WeightedScore)
                .Take(3)
                .ToArray();

            if (drivers.Length == 0)
            {
                return "No risk factor scored above zero.";
            }

            return string.Join(" ", drivers.Select(d => d.Explanation));
        }
    }
}

/// <summary>
/// Scores changed files from six weighted, individually explained factors.
/// </summary>
/// <remarks>
/// Every factor is normalised to 0-100 against a configured saturation point, then combined as a
/// weighted mean over the factors that could actually be computed. Two consequences are
/// deliberate: a missing coverage report does not silently drag every score down, and changing a
/// weight to zero removes a factor's influence while keeping its explanation visible, which is
/// what makes the weights tunable rather than mysterious.
/// </remarks>
public sealed class RiskScorer
{
    private readonly RiskOptions _options;
    private readonly ILogger<RiskScorer> _logger;

    /// <summary>Initialises the scorer.</summary>
    /// <param name="options">Bound analyzer options.</param>
    /// <param name="logger">Logger.</param>
    public RiskScorer(IOptions<AnalyzerOptions> options, ILogger<RiskScorer> logger)
    {
        ArgumentNullException.ThrowIfNull(options);
        _options = options.Value.Risk;
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
    }

    /// <summary>Scores every changed file.</summary>
    /// <param name="changes">The change set.</param>
    /// <param name="history">Per-file history facts.</param>
    /// <param name="graph">The dependency graph, for blast radius.</param>
    /// <param name="coverage">Coverage data, possibly empty.</param>
    /// <param name="maxTransitiveDepth">Depth limit for the blast-radius walk.</param>
    /// <returns>The scores, highest first.</returns>
    public IReadOnlyList<FileRisk> Score(
        ChangeSet changes,
        IReadOnlyDictionary<string, FileHistory> history,
        RoslynDependencyGraph graph,
        CoverageMap coverage,
        int maxTransitiveDepth)
    {
        ArgumentNullException.ThrowIfNull(changes);
        ArgumentNullException.ThrowIfNull(history);
        ArgumentNullException.ThrowIfNull(graph);
        ArgumentNullException.ThrowIfNull(coverage);

        var results = new List<FileRisk>(changes.Files.Count);

        foreach (ChangedFile file in changes.Files)
        {
            FileHistory facts = history.TryGetValue(file.Path, out FileHistory? found)
                ? found
                : FileHistory.Empty(file.Path);

            var factors = new List<RiskFactor>
            {
                Churn(facts),
                AuthorSpread(facts),
                DefectDensity(facts),
                BlastRadius(file, graph, maxTransitiveDepth),
                Coverage(file, coverage),
                DiffSize(file),
            };

            int score = Combine(factors);
            results.Add(new FileRisk(file.Path, score, Band(score), factors));
        }

        _logger.LogInformation("Scored {Count} changed file(s)", results.Count);

        return results
            .OrderByDescending(r => r.Score)
            .ThenBy(r => r.Path, StringComparer.Ordinal)
            .ToArray();
    }

    /// <summary>
    /// Combines factors as a weighted mean over those that could be computed.
    /// </summary>
    /// <param name="factors">The factors.</param>
    /// <returns>The 0-100 overall score.</returns>
    internal static int Combine(IReadOnlyList<RiskFactor> factors)
    {
        double totalWeight = factors.Where(f => f.Available).Sum(f => f.Weight);

        if (totalWeight <= 0)
        {
            return 0;
        }

        double weighted = factors.Where(f => f.Available).Sum(f => f.WeightedScore);
        return (int)Math.Round(Math.Clamp(weighted / totalWeight, 0, 100), MidpointRounding.AwayFromZero);
    }

    /// <summary>Scales a raw value against a saturation point onto 0-100.</summary>
    /// <param name="value">The raw value.</param>
    /// <param name="saturation">The value at which the factor scores 100.</param>
    /// <returns>The scaled sub-score.</returns>
    internal static double Scale(double value, double saturation) =>
        saturation <= 0 ? 0 : Math.Clamp(value / saturation, 0, 1) * 100;

    private RiskLevel Band(int score) =>
        score >= _options.HighRiskThreshold ? RiskLevel.High
        : score >= _options.MediumRiskThreshold ? RiskLevel.Medium
        : RiskLevel.Low;

    private RiskFactor Churn(FileHistory facts)
    {
        double score = Scale(facts.CommitCount, _options.ChurnSaturation);

        return new RiskFactor(
            "Churn",
            score,
            _options.ChurnWeight,
            facts.CommitCount == 0
                ? "It has no recent commit history (new or rarely touched)."
                : $"It changed in {facts.CommitCount} of the last {_options.HistoryCommits} commits — "
                  + "frequently edited code is where defects concentrate.");
    }

    private RiskFactor AuthorSpread(FileHistory facts)
    {
        double score = Scale(facts.DistinctAuthors, _options.AuthorSaturation);

        return new RiskFactor(
            "Author spread",
            score,
            _options.AuthorSpreadWeight,
            facts.DistinctAuthors <= 1
                ? "It has a single author, so ownership is clear."
                : $"{facts.DistinctAuthors} different people have edited it — diffuse ownership means "
                  + "no one holds the whole picture.");
    }

    private RiskFactor DefectDensity(FileHistory facts)
    {
        double score = facts.DefectRatio * 100;

        return new RiskFactor(
            "Defect density",
            score,
            _options.DefectDensityWeight,
            facts.DefectFixCommits == 0
                ? "None of its past commits look like defect fixes."
                : $"{facts.DefectFixCommits} of its {facts.CommitCount} commits were fixes "
                  + $"({facts.DefectRatio:P0}) — code that keeps needing fixing tends to need fixing again.");
    }

    private RiskFactor BlastRadius(ChangedFile file, RoslynDependencyGraph graph, int maxDepth)
    {
        if (!file.IsCSharp)
        {
            return new RiskFactor(
                "Blast radius",
                0,
                _options.BlastRadiusWeight,
                "Blast radius is not computable for a non-C# file.",
                Available: false);
        }

        IReadOnlyCollection<string> declared = graph.TypesIn(file.Path);
        int dependents = declared.Count == 0 ? 0 : graph.TransitiveDependents(declared, maxDepth).Count;
        double score = Scale(dependents, _options.BlastRadiusSaturation);

        return new RiskFactor(
            "Blast radius",
            score,
            _options.BlastRadiusWeight,
            dependents == 0
                ? "Nothing else in the repository references its types."
                : $"{dependents} type(s) transitively depend on it, so a mistake here propagates widely.");
    }

    private RiskFactor Coverage(ChangedFile file, CoverageMap coverage)
    {
        double? covered = coverage.CoveredFraction(file.Path, file.Hunks.SelectMany(h => h.Lines));

        if (covered is null)
        {
            // Reported as unavailable, not as zero. Treating "no data" as "no coverage" would make
            // every score in a repository without coverage instrumentation look alarming, and the
            // alarm would carry no information.
            return new RiskFactor(
                "Test coverage",
                0,
                _options.CoverageWeight,
                coverage.HasData
                    ? "No coverage data exists for the changed lines."
                    : "No coverage report was found, so this factor was excluded from the score.",
                Available: false);
        }

        double score = (1 - covered.Value) * 100;

        return new RiskFactor(
            "Test coverage",
            score,
            _options.CoverageWeight,
            covered.Value >= 0.99
                ? "Every changed line is covered by an existing test."
                : $"Only {covered.Value:P0} of the changed lines are covered by existing tests.");
    }

    private RiskFactor DiffSize(ChangedFile file)
    {
        double score = Scale(file.LinesChanged, _options.DiffSizeSaturation);

        return new RiskFactor(
            "Diff size",
            score,
            _options.DiffSizeWeight,
            string.Create(
                CultureInfo.InvariantCulture,
                $"{file.LinesChanged} line(s) changed (+{file.LinesAdded}/-{file.LinesDeleted}) — larger diffs are harder to review carefully."));
    }
}
