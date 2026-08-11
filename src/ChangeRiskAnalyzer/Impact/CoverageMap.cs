using System.Globalization;
using System.Xml.Linq;
using ChangeRiskAnalyzer.Configuration;
using Microsoft.Extensions.Logging;

namespace ChangeRiskAnalyzer.Impact;

/// <summary>
/// Line coverage read from Cobertura XML, used as the historical signal that complements the
/// static pass.
/// </summary>
/// <remarks>
/// The static pass cannot see through reflection, dependency injection, or anything resolved by
/// string name at run time — all of which are common in the exact code that most needs testing.
/// Coverage data records what actually executed, so it catches those edges. It has the opposite
/// weakness: it only knows about code paths some existing test already ran, so it can never
/// suggest a test for genuinely new code. Using both is what makes the combination worth the
/// complexity.
/// </remarks>
public sealed class CoverageMap
{
    private readonly Dictionary<string, HashSet<int>> _coveredLines;
    private readonly Dictionary<string, HashSet<int>> _knownLines;

    private CoverageMap(
        Dictionary<string, HashSet<int>> coveredLines,
        Dictionary<string, HashSet<int>> knownLines,
        int reportCount)
    {
        _coveredLines = coveredLines;
        _knownLines = knownLines;
        ReportCount = reportCount;
    }

    /// <summary>How many coverage reports were found and parsed.</summary>
    public int ReportCount { get; }

    /// <summary>Whether any coverage data was available at all.</summary>
    public bool HasData => ReportCount > 0 && _knownLines.Count > 0;

    /// <summary>An empty map, used when no coverage report exists.</summary>
    public static CoverageMap Empty { get; } = new([], [], 0);

    /// <summary>
    /// Finds and parses every coverage report matching the configured patterns.
    /// </summary>
    /// <param name="rootDirectory">The repository root.</param>
    /// <param name="options">Impact options naming the report patterns.</param>
    /// <param name="logger">Logger.</param>
    /// <returns>The parsed map, or <see cref="Empty"/> when nothing was found.</returns>
    public static CoverageMap Load(string rootDirectory, ImpactOptions options, ILogger logger)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(rootDirectory);
        ArgumentNullException.ThrowIfNull(options);

        var covered = new Dictionary<string, HashSet<int>>(StringComparer.OrdinalIgnoreCase);
        var known = new Dictionary<string, HashSet<int>>(StringComparer.OrdinalIgnoreCase);
        int reports = 0;

        foreach (string file in FindReports(rootDirectory, options))
        {
            try
            {
                Parse(XDocument.Load(file), rootDirectory, covered, known);
                reports++;
                logger.LogInformation("Loaded coverage report {File}", Path.GetRelativePath(rootDirectory, file));
            }
            catch (Exception ex) when (ex is System.Xml.XmlException or IOException or UnauthorizedAccessException)
            {
                logger.LogWarning(ex, "Could not parse coverage report {File}", file);
            }
        }

        if (reports == 0)
        {
            logger.LogInformation(
                "No coverage report found. The coverage risk factor will be reported as unavailable " +
                "rather than assumed to be zero.");
        }

        return new CoverageMap(covered, known, reports);
    }

    /// <summary>
    /// The fraction of the given lines that are covered.
    /// </summary>
    /// <param name="filePath">Repository-relative path.</param>
    /// <param name="lines">The lines to check.</param>
    /// <returns>
    /// The covered fraction, or <see langword="null"/> when this file appears in no coverage
    /// report. Null is not zero: "we have no data" and "nothing is covered" call for very
    /// different responses from a release manager, and collapsing them would be dishonest.
    /// </returns>
    public double? CoveredFraction(string filePath, IEnumerable<int> lines)
    {
        ArgumentNullException.ThrowIfNull(lines);

        if (!HasData || !_knownLines.TryGetValue(filePath, out HashSet<int>? knownForFile))
        {
            return null;
        }

        _coveredLines.TryGetValue(filePath, out HashSet<int>? coveredForFile);

        // Only lines the coverage tool considered coverable are counted. Braces, blank lines and
        // comments appear in a diff but are not instrumentable, and counting them as "uncovered"
        // would penalise a file for having formatting.
        int[] measurable = lines.Where(knownForFile.Contains).ToArray();
        if (measurable.Length == 0)
        {
            return null;
        }

        int hit = coveredForFile is null ? 0 : measurable.Count(coveredForFile.Contains);
        return (double)hit / measurable.Length;
    }

    /// <summary>Every file the coverage data mentions.</summary>
    public IReadOnlyCollection<string> CoveredFiles => _knownLines.Keys;

    private static IEnumerable<string> FindReports(string rootDirectory, ImpactOptions options)
    {
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (string pattern in options.CoverageReportPatterns)
        {
            string fileName = Path.GetFileName(pattern);
            if (string.IsNullOrEmpty(fileName))
            {
                continue;
            }

            IEnumerable<string> matches;
            try
            {
                matches = Directory.EnumerateFiles(rootDirectory, fileName, SearchOption.AllDirectories);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                continue;
            }

            foreach (string match in matches)
            {
                if (seen.Add(match))
                {
                    yield return match;
                }
            }
        }
    }

    private static void Parse(
        XDocument document,
        string rootDirectory,
        Dictionary<string, HashSet<int>> covered,
        Dictionary<string, HashSet<int>> known)
    {
        // Cobertura paths may be absolute, or relative to one of the <source> roots. Both forms
        // have to be reduced to a repository-relative path or nothing will ever match a diff.
        string[] sources = document
            .Descendants("source")
            .Select(s => s.Value.Trim())
            .Where(s => s.Length > 0)
            .ToArray();

        foreach (XElement classElement in document.Descendants("class"))
        {
            string? rawPath = classElement.Attribute("filename")?.Value;
            if (string.IsNullOrWhiteSpace(rawPath))
            {
                continue;
            }

            string? relative = ToRepositoryRelative(rawPath, sources, rootDirectory);
            if (relative is null)
            {
                continue;
            }

            foreach (XElement lineElement in classElement.Descendants("line"))
            {
                if (!int.TryParse(
                        lineElement.Attribute("number")?.Value,
                        NumberStyles.Integer,
                        CultureInfo.InvariantCulture,
                        out int number))
                {
                    continue;
                }

                Add(known, relative, number);

                if (int.TryParse(
                        lineElement.Attribute("hits")?.Value,
                        NumberStyles.Integer,
                        CultureInfo.InvariantCulture,
                        out int hits) && hits > 0)
                {
                    Add(covered, relative, number);
                }
            }
        }
    }

    private static string? ToRepositoryRelative(string rawPath, string[] sources, string rootDirectory)
    {
        string normalised = rawPath.Replace('\\', '/');

        foreach (string candidate in Candidates(normalised, sources))
        {
            if (!Path.IsPathRooted(candidate))
            {
                return candidate.Replace('\\', '/');
            }

            string relative = Path.GetRelativePath(rootDirectory, candidate).Replace('\\', '/');
            if (!relative.StartsWith("..", StringComparison.Ordinal))
            {
                return relative;
            }
        }

        return null;
    }

    private static IEnumerable<string> Candidates(string normalised, string[] sources)
    {
        yield return normalised;

        foreach (string source in sources)
        {
            yield return Path.Combine(source, normalised);
        }
    }

    private static void Add(Dictionary<string, HashSet<int>> map, string path, int line)
    {
        if (!map.TryGetValue(path, out HashSet<int>? set))
        {
            set = [];
            map[path] = set;
        }

        set.Add(line);
    }
}
