namespace ChangeRiskAnalyzer.Configuration;

/// <summary>
/// Root configuration. Every risk weight and threshold lives here rather than in code, because a
/// team's idea of what makes a change risky is a policy decision, not a property of the tool.
/// </summary>
public sealed class AnalyzerOptions
{
    /// <summary>The configuration section these options bind from.</summary>
    public const string SectionName = "ChangeRiskAnalyzer";

    /// <summary>Risk scoring weights and inputs.</summary>
    public RiskOptions Risk { get; set; } = new();

    /// <summary>Test impact mapping settings.</summary>
    public ImpactOptions Impact { get; set; } = new();

    /// <summary>Optional LLM pass settings.</summary>
    public LlmOptions Llm { get; set; } = new();
}

/// <summary>
/// Weights for the six risk factors, plus the inputs they are computed from.
/// </summary>
/// <remarks>
/// Weights are relative, not percentages: each factor produces a 0-100 sub-score, and the final
/// score is their weighted mean. Setting a weight to zero disables a factor without removing its
/// explanation from the report, which is useful when calibrating.
/// </remarks>
public sealed class RiskOptions
{
    /// <summary>How many commits of history to consider for churn and defect density.</summary>
    public int HistoryCommits { get; set; } = 200;

    /// <summary>Weight of code churn — how often the file has changed recently.</summary>
    public double ChurnWeight { get; set; } = 1.0;

    /// <summary>Weight of author spread — how many distinct people have touched the file.</summary>
    public double AuthorSpreadWeight { get; set; } = 0.8;

    /// <summary>Weight of historical defect density — how often its changes were fixes.</summary>
    public double DefectDensityWeight { get; set; } = 1.5;

    /// <summary>Weight of blast radius — how many types transitively depend on it.</summary>
    public double BlastRadiusWeight { get; set; } = 1.5;

    /// <summary>Weight of missing test coverage on the changed lines.</summary>
    public double CoverageWeight { get; set; } = 1.2;

    /// <summary>Weight of raw diff size.</summary>
    public double DiffSizeWeight { get; set; } = 0.6;

    /// <summary>Commit-message patterns that mark a commit as a defect fix.</summary>
    public IList<string> DefectCommitPatterns { get; set; } =
    [
        @"\bfix(e[sd])?\b",
        @"\bbug\b",
        @"\bhotfix\b",
        @"\bpatch(e[sd])?\b",
        @"\bregression\b",
        @"\brevert\b",
        @"\bdefect\b",
        @"\bissue #?\d+\b",
    ];

    /// <summary>Churn at or above this many commits scores 100 on the churn factor.</summary>
    public int ChurnSaturation { get; set; } = 25;

    /// <summary>Author count at or above this scores 100 on the author-spread factor.</summary>
    public int AuthorSaturation { get; set; } = 8;

    /// <summary>Transitive dependents at or above this score 100 on the blast-radius factor.</summary>
    public int BlastRadiusSaturation { get; set; } = 30;

    /// <summary>Changed lines at or above this score 100 on the diff-size factor.</summary>
    public int DiffSizeSaturation { get; set; } = 400;

    /// <summary>Score at or above which a file is reported as high risk.</summary>
    public int HighRiskThreshold { get; set; } = 70;

    /// <summary>Score at or above which a file is reported as medium risk.</summary>
    public int MediumRiskThreshold { get; set; } = 40;
}

/// <summary>Test impact mapping settings.</summary>
public sealed class ImpactOptions
{
    /// <summary>File-name patterns that identify a test file.</summary>
    public IList<string> TestFilePatterns { get; set; } = ["*Tests.cs", "*Test.cs", "*Spec.cs", "*Fixture.cs"];

    /// <summary>Directory names that identify a test project.</summary>
    public IList<string> TestDirectoryNames { get; set; } = ["test", "tests", "spec", "specs"];

    /// <summary>
    /// How many edges to follow from a changed type before giving up. Unbounded transitive walks
    /// on a large solution select the entire suite, which is the same as selecting nothing.
    /// </summary>
    public int MaxTransitiveDepth { get; set; } = 5;

    /// <summary>Glob patterns for coverage reports, relative to the repository root.</summary>
    public IList<string> CoverageReportPatterns { get; set; } =
    [
        "**/coverage.cobertura.xml",
        "**/TestResults/**/coverage.cobertura.xml",
    ];

    /// <summary>Directories excluded from Roslyn parsing.</summary>
    public IList<string> ExcludedDirectories { get; set; } = ["bin", "obj", ".git", "node_modules", "packages"];
}

/// <summary>Which LLM provider to use, if any.</summary>
public enum LlmProvider
{
    /// <summary>No LLM. The tool degrades to static analysis only.</summary>
    None = 0,

    /// <summary>Anthropic Claude via the Messages API.</summary>
    Anthropic = 1,

    /// <summary>OpenAI via the Chat Completions API.</summary>
    OpenAi = 2,
}

/// <summary>
/// Optional LLM pass settings.
/// </summary>
/// <remarks>
/// API keys are never configured here and never committed. They are read from the environment
/// variable named by <see cref="ApiKeyEnvironmentVariable"/>, and a missing key disables the LLM
/// pass with a warning rather than failing the run.
/// </remarks>
public sealed class LlmOptions
{
    /// <summary>Which provider to call.</summary>
    public LlmProvider Provider { get; set; } = LlmProvider.None;

    /// <summary>The model identifier to request.</summary>
    public string Model { get; set; } = "claude-sonnet-4-5";

    /// <summary>The environment variable holding the API key. Never the key itself.</summary>
    public string ApiKeyEnvironmentVariable { get; set; } = "ANTHROPIC_API_KEY";

    /// <summary>Maximum tokens to request in the response.</summary>
    public int MaxTokens { get; set; } = 4096;

    /// <summary>Request timeout in seconds.</summary>
    public int TimeoutSeconds { get; set; } = 120;

    /// <summary>Directory for the response cache, keyed by diff hash.</summary>
    public string CacheDirectory { get; set; } = ".cra-cache";

    /// <summary>Whether to cache responses.</summary>
    public bool EnableCache { get; set; } = true;

    /// <summary>
    /// Maximum diff characters sent to the model. A very large diff is truncated rather than
    /// rejected, and the report says so.
    /// </summary>
    public int MaxDiffCharacters { get; set; } = 60_000;
}
