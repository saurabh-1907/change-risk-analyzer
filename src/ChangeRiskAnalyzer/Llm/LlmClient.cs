using System.Globalization;
using System.Net.Http;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using ChangeRiskAnalyzer.Configuration;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace ChangeRiskAnalyzer.Llm;

/// <summary>
/// Calls Anthropic or OpenAI behind one interface, with a local response cache.
/// </summary>
/// <remarks>
/// Both providers are wire-compatible enough that one class can serve both: the difference is the
/// endpoint, the auth header and where the text sits in the response envelope. Keeping them
/// together avoids two near-identical classes drifting apart.
/// </remarks>
public sealed class LlmClient : ILlmClient
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNameCaseInsensitive = true,
    };

    private readonly LlmOptions _options;
    private readonly HttpClient _http;
    private readonly ILogger<LlmClient> _logger;
    private readonly string? _apiKey;
    private readonly string _cacheDirectory;

    /// <summary>Initialises the client.</summary>
    /// <param name="options">Bound analyzer options.</param>
    /// <param name="httpClient">The HTTP client to use.</param>
    /// <param name="logger">Logger.</param>
    /// <param name="repositoryRoot">Repository root, used to resolve a relative cache directory.</param>
    public LlmClient(
        IOptions<AnalyzerOptions> options,
        HttpClient httpClient,
        ILogger<LlmClient> logger,
        string repositoryRoot)
    {
        ArgumentNullException.ThrowIfNull(options);
        _options = options.Value.Llm;
        _http = httpClient ?? throw new ArgumentNullException(nameof(httpClient));
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));

        // Keys come from the environment only, never from configuration and never from a file that
        // could be committed. A missing key disables the pass rather than failing the run.
        _apiKey = Environment.GetEnvironmentVariable(_options.ApiKeyEnvironmentVariable);

        _cacheDirectory = Path.IsPathRooted(_options.CacheDirectory)
            ? _options.CacheDirectory
            : Path.Combine(repositoryRoot, _options.CacheDirectory);

        _http.Timeout = TimeSpan.FromSeconds(_options.TimeoutSeconds);

        if (_options.Provider != LlmProvider.None && string.IsNullOrWhiteSpace(_apiKey))
        {
            _logger.LogWarning(
                "LLM provider {Provider} is configured but {Variable} is not set. " +
                "The LLM pass is disabled; static analysis will still run.",
                _options.Provider,
                _options.ApiKeyEnvironmentVariable);
        }
    }

    /// <inheritdoc />
    public bool IsEnabled => _options.Provider != LlmProvider.None && !string.IsNullOrWhiteSpace(_apiKey);

    /// <inheritdoc />
    public string Description => IsEnabled
        ? $"{_options.Provider} / {_options.Model}"
        : $"disabled ({(_options.Provider == LlmProvider.None ? "no provider configured" : $"{_options.ApiKeyEnvironmentVariable} not set")})";

    /// <inheritdoc />
    public async Task<LlmAnalysis> AnalyseAsync(
        string unifiedDiff,
        IReadOnlyList<string> uncoveredPaths,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(unifiedDiff);
        ArgumentNullException.ThrowIfNull(uncoveredPaths);

        if (!IsEnabled)
        {
            return LlmAnalysis.Disabled;
        }

        bool truncated = unifiedDiff.Length > _options.MaxDiffCharacters;
        string diff = truncated ? unifiedDiff[.._options.MaxDiffCharacters] : unifiedDiff;

        string cacheKey = ComputeCacheKey(diff, uncoveredPaths);

        if (TryReadCache(cacheKey, out LlmAnalysis? cached) && cached is not null)
        {
            _logger.LogInformation("Using cached LLM analysis for diff {Key}", cacheKey[..8]);
            return cached with { FromCache = true, Truncated = truncated };
        }

        try
        {
            string responseText = await CallProviderAsync(diff, uncoveredPaths, cancellationToken);
            LlmAnalysis analysis = ParseResponse(responseText) with { Truncated = truncated };

            WriteCache(cacheKey, analysis);
            return analysis;
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or JsonException or InvalidOperationException)
        {
            // Degrade, never crash. A release gate that goes red because a third-party API had a
            // bad minute is a gate people learn to bypass.
            _logger.LogWarning(
                ex,
                "The LLM pass failed and was skipped. Static analysis results are unaffected.");

            return LlmAnalysis.Disabled;
        }
    }

    /// <summary>
    /// Derives the cache key from the diff and the uncovered-path list.
    /// </summary>
    /// <remarks>
    /// The model identifier is part of the key so that switching models does not silently serve
    /// another model's answer.
    /// </remarks>
    /// <param name="diff">The diff being analysed.</param>
    /// <param name="uncoveredPaths">The uncovered paths included in the prompt.</param>
    /// <returns>A hex-encoded SHA-256 key.</returns>
    internal string ComputeCacheKey(string diff, IReadOnlyList<string> uncoveredPaths)
    {
        // A unit separator keeps the fields unambiguous, so no combination of model name and diff
        // content can collide with a different combination.
        string payload = string.Join(
            "\u001F",
            _options.Provider.ToString(),
            _options.Model,
            diff,
            string.Join(',', uncoveredPaths.Order(StringComparer.Ordinal)));

        return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(payload))).ToLowerInvariant();
    }

    private async Task<string> CallProviderAsync(
        string diff,
        IReadOnlyList<string> uncoveredPaths,
        CancellationToken cancellationToken)
    {
        string prompt = BuildPrompt(diff, uncoveredPaths);

        using HttpRequestMessage request = _options.Provider switch
        {
            LlmProvider.Anthropic => BuildAnthropicRequest(prompt),
            LlmProvider.OpenAi => BuildOpenAiRequest(prompt),
            _ => throw new InvalidOperationException($"Provider '{_options.Provider}' cannot be called."),
        };

        using HttpResponseMessage response = await _http.SendAsync(request, cancellationToken);

        if (!response.IsSuccessStatusCode)
        {
            string body = await response.Content.ReadAsStringAsync(cancellationToken);
            throw new HttpRequestException(
                $"{_options.Provider} returned {(int)response.StatusCode}: {Truncate(body, 500)}");
        }

        using JsonDocument document = JsonDocument.Parse(
            await response.Content.ReadAsStreamAsync(cancellationToken));

        return _options.Provider switch
        {
            LlmProvider.Anthropic => document.RootElement
                .GetProperty("content")[0].GetProperty("text").GetString() ?? string.Empty,
            LlmProvider.OpenAi => document.RootElement
                .GetProperty("choices")[0].GetProperty("message").GetProperty("content").GetString() ?? string.Empty,
            _ => string.Empty,
        };
    }

    private HttpRequestMessage BuildAnthropicRequest(string prompt)
    {
        var request = new HttpRequestMessage(HttpMethod.Post, "https://api.anthropic.com/v1/messages")
        {
            Content = JsonContent.Create(new
            {
                model = _options.Model,
                max_tokens = _options.MaxTokens,
                messages = new[] { new { role = "user", content = prompt } },
            }),
        };

        request.Headers.Add("x-api-key", _apiKey);
        request.Headers.Add("anthropic-version", "2023-06-01");
        return request;
    }

    private HttpRequestMessage BuildOpenAiRequest(string prompt)
    {
        var request = new HttpRequestMessage(HttpMethod.Post, "https://api.openai.com/v1/chat/completions")
        {
            Content = JsonContent.Create(new
            {
                model = _options.Model,
                max_tokens = _options.MaxTokens,
                messages = new[] { new { role = "user", content = prompt } },
            }),
        };

        request.Headers.Authorization = new System.Net.Http.Headers.AuthenticationHeaderValue("Bearer", _apiKey);
        return request;
    }

    private static string BuildPrompt(string diff, IReadOnlyList<string> uncoveredPaths)
    {
        string uncovered = uncoveredPaths.Count == 0
            ? "(none identified)"
            : string.Join('\n', uncoveredPaths.Select(p => $"- {p}"));

        return $$"""
            You are reviewing a Git diff for a release manager who must decide whether it is safe to ship.

            Respond with a single JSON object and nothing else â€” no prose, no markdown fence. Schema:

            {
              "summary": "what this change is trying to do, 2-4 plain-English sentences",
              "riskyPatterns": [
                { "file": "path", "pattern": "short category", "detail": "what and why it matters" }
              ],
              "suggestedTests": [
                { "name": "TestMethodName", "rationale": "the code path this covers", "nunitCode": "a compilable NUnit [Test] method" }
              ]
            }

            For riskyPatterns, look specifically for:
              - exceptions caught and swallowed without logging or rethrowing
              - changed signatures or behaviour of public API surface
              - altered concurrency, locking, or async/await patterns
              - modified error handling or retry behaviour
              - removed or weakened input validation

            Only report patterns you can actually see in the diff. Do not speculate about code you
            were not shown. If you find nothing in a category, omit it rather than inventing one.

            For suggestedTests, propose tests only for changed code paths in these files, which
            currently have no covering test:
            {{uncovered}}

            The diff:

            ```diff
            {{diff}}
            ```
            """;
    }

    /// <summary>
    /// Extracts the JSON object from a model response.
    /// </summary>
    /// <remarks>
    /// Models sometimes wrap JSON in a markdown fence or add a sentence before it despite being
    /// told not to. Locating the outermost braces is more robust than trusting the instruction,
    /// and a parse failure degrades to an empty analysis rather than failing the run.
    /// </remarks>
    /// <param name="responseText">The raw model output.</param>
    /// <returns>The parsed analysis.</returns>
    internal static LlmAnalysis ParseResponse(string responseText)
    {
        if (string.IsNullOrWhiteSpace(responseText))
        {
            return LlmAnalysis.Disabled;
        }

        int start = responseText.IndexOf('{', StringComparison.Ordinal);
        int end = responseText.LastIndexOf('}');

        if (start < 0 || end <= start)
        {
            return LlmAnalysis.Disabled;
        }

        try
        {
            LlmResponsePayload? payload = JsonSerializer.Deserialize<LlmResponsePayload>(
                responseText[start..(end + 1)],
                JsonOptions);

            if (payload is null)
            {
                return LlmAnalysis.Disabled;
            }

            return new LlmAnalysis(
                payload.Summary ?? string.Empty,
                payload.RiskyPatterns?
                    .Where(p => !string.IsNullOrWhiteSpace(p.Pattern))
                    .Select(p => new RiskyPattern(p.File ?? "(unknown)", p.Pattern!, p.Detail ?? string.Empty))
                    .ToArray() ?? [],
                payload.SuggestedTests?
                    .Where(t => !string.IsNullOrWhiteSpace(t.Name))
                    .Select(t => new SuggestedTest(t.Name!, t.Rationale ?? string.Empty, t.NUnitCode ?? string.Empty))
                    .ToArray() ?? []);
        }
        catch (JsonException)
        {
            return LlmAnalysis.Disabled;
        }
    }

    private bool TryReadCache(string key, out LlmAnalysis? analysis)
    {
        analysis = null;

        if (!_options.EnableCache)
        {
            return false;
        }

        string path = Path.Combine(_cacheDirectory, key + ".json");

        try
        {
            if (!File.Exists(path))
            {
                return false;
            }

            analysis = JsonSerializer.Deserialize<LlmAnalysis>(File.ReadAllText(path), JsonOptions);
            return analysis is not null;
        }
        catch (Exception ex) when (ex is IOException or JsonException or UnauthorizedAccessException)
        {
            return false;
        }
    }

    private void WriteCache(string key, LlmAnalysis analysis)
    {
        if (!_options.EnableCache)
        {
            return;
        }

        try
        {
            Directory.CreateDirectory(_cacheDirectory);
            File.WriteAllText(
                Path.Combine(_cacheDirectory, key + ".json"),
                JsonSerializer.Serialize(analysis, JsonOptions));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            _logger.LogDebug(ex, "Could not write the LLM cache entry");
        }
    }

    private static string Truncate(string value, int max) =>
        value.Length <= max ? value : string.Create(CultureInfo.InvariantCulture, $"{value[..max]}â€¦");

    private sealed class LlmResponsePayload
    {
        public string? Summary { get; set; }

        public List<PatternPayload>? RiskyPatterns { get; set; }

        public List<TestPayload>? SuggestedTests { get; set; }
    }

    private sealed class PatternPayload
    {
        public string? File { get; set; }

        public string? Pattern { get; set; }

        public string? Detail { get; set; }
    }

    private sealed class TestPayload
    {
        public string? Name { get; set; }

        public string? Rationale { get; set; }

        public string? NUnitCode { get; set; }
    }
}
