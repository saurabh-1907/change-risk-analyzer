namespace ChangeRiskAnalyzer.Llm;

/// <summary>A risky pattern the model spotted in the diff.</summary>
/// <param name="File">The file it appears in, as reported by the model.</param>
/// <param name="Pattern">A short category, for example "swallowed exception".</param>
/// <param name="Detail">What was found and why it matters.</param>
public sealed record RiskyPattern(string File, string Pattern, string Detail);

/// <summary>A test the model suggests writing for an uncovered path.</summary>
/// <param name="Name">A proposed test method name.</param>
/// <param name="Rationale">The code path it would cover.</param>
/// <param name="NUnitCode">A draft NUnit test.</param>
public sealed record SuggestedTest(string Name, string Rationale, string NUnitCode);

/// <summary>The model's analysis of a change.</summary>
/// <param name="Summary">What the change is trying to do, in plain English.</param>
/// <param name="RiskyPatterns">Risky patterns found in the diff.</param>
/// <param name="SuggestedTests">Draft tests for uncovered paths.</param>
/// <param name="FromCache">Whether this came from the local cache rather than the provider.</param>
/// <param name="Truncated">Whether the diff was truncated before being sent.</param>
public sealed record LlmAnalysis(
    string Summary,
    IReadOnlyList<RiskyPattern> RiskyPatterns,
    IReadOnlyList<SuggestedTest> SuggestedTests,
    bool FromCache = false,
    bool Truncated = false)
{
    /// <summary>An empty analysis, used when the LLM pass is disabled or failed.</summary>
    public static LlmAnalysis Disabled { get; } = new(string.Empty, [], []);

    /// <summary>Whether this analysis carries anything worth reporting.</summary>
    public bool HasContent =>
        !string.IsNullOrWhiteSpace(Summary) || RiskyPatterns.Count > 0 || SuggestedTests.Count > 0;
}

/// <summary>
/// A provider-agnostic LLM client.
/// </summary>
/// <remarks>
/// <para>
/// The interface exists so the tool is not welded to one vendor, and so the disabled case is a
/// first-class implementation (<see cref="NullLlmClient"/>) rather than a null check scattered
/// through the pipeline. Every caller can assume it gets a client.
/// </para>
/// <para>
/// Implementations must never throw for a provider-side failure. A rate limit, an expired key or
/// a network outage degrades the run to static analysis; it does not fail a release gate, because
/// a gate that goes red when a third-party API is down teaches people to bypass the gate.
/// </para>
/// </remarks>
public interface ILlmClient
{
    /// <summary>Whether this client will actually call a provider.</summary>
    bool IsEnabled { get; }

    /// <summary>A description of the provider and model, for the report.</summary>
    string Description { get; }

    /// <summary>Analyses a diff.</summary>
    /// <param name="unifiedDiff">The unified diff.</param>
    /// <param name="uncoveredPaths">Files with changed lines no test covers.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>
    /// The analysis, or <see cref="LlmAnalysis.Disabled"/> when the pass is off or the provider
    /// could not be reached. Never throws for a provider failure.
    /// </returns>
    Task<LlmAnalysis> AnalyseAsync(
        string unifiedDiff,
        IReadOnlyList<string> uncoveredPaths,
        CancellationToken cancellationToken = default);
}

/// <summary>
/// The no-op client used when no provider is configured.
/// </summary>
public sealed class NullLlmClient : ILlmClient
{
    /// <inheritdoc />
    public bool IsEnabled => false;

    /// <inheritdoc />
    public string Description => "disabled (no provider configured)";

    /// <inheritdoc />
    public Task<LlmAnalysis> AnalyseAsync(
        string unifiedDiff,
        IReadOnlyList<string> uncoveredPaths,
        CancellationToken cancellationToken = default) => Task.FromResult(LlmAnalysis.Disabled);
}
