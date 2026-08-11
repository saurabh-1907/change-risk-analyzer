using System.IO.Enumeration;
using ChangeRiskAnalyzer.Configuration;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.Extensions.Logging;

namespace ChangeRiskAnalyzer.Impact;

/// <summary>One declared type and where it lives.</summary>
/// <param name="Name">The type's simple name.</param>
/// <param name="FullName">Namespace-qualified name.</param>
/// <param name="FilePath">Repository-relative file that declares it.</param>
/// <param name="IsTestType">Whether the type looks like a test class.</param>
public sealed record TypeNode(string Name, string FullName, string FilePath, bool IsTestType);

/// <summary>
/// A type-level dependency graph built by parsing C# syntax.
/// </summary>
/// <remarks>
/// <para>
/// This is a <b>syntactic</b> graph, not a semantically compiled one. It parses every
/// <c>.cs</c> file, records the types each file declares, and records every identifier that
/// matches a known type name as an edge. That trade-off is deliberate: a full Roslyn compilation
/// needs every project to restore and build, which a pre-merge risk tool cannot assume, and takes
/// minutes on a large solution.
/// </para>
/// <para>
/// The cost is precision. Two types sharing a simple name in different namespaces are conflated,
/// and an identifier that merely happens to match a type name creates a false edge. Both err
/// toward selecting <i>more</i> tests than strictly necessary, which is the safe direction for a
/// tool whose failure mode is "you skipped the test that would have caught it". The real gaps —
/// reflection and DI wiring — are covered by the coverage pass instead, and anything neither pass
/// can map is reported as unmapped rather than silently dropped.
/// </para>
/// </remarks>
public sealed class RoslynDependencyGraph
{
    private readonly Dictionary<string, List<TypeNode>> _typesByName = new(StringComparer.Ordinal);
    private readonly Dictionary<string, HashSet<string>> _typesByFile = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, HashSet<string>> _dependents = new(StringComparer.Ordinal);
    private readonly ILogger _logger;

    private RoslynDependencyGraph(ILogger logger) => _logger = logger;

    /// <summary>Every type the graph knows about.</summary>
    public IReadOnlyCollection<TypeNode> AllTypes => _typesByName.Values.SelectMany(v => v).ToArray();

    /// <summary>How many files were parsed.</summary>
    public int FileCount => _typesByFile.Count;

    /// <summary>
    /// Parses every C# file under <paramref name="rootDirectory"/> and builds the graph.
    /// </summary>
    /// <param name="rootDirectory">The repository root.</param>
    /// <param name="options">Impact options controlling exclusions and test detection.</param>
    /// <param name="logger">Logger.</param>
    /// <returns>The built graph.</returns>
    public static RoslynDependencyGraph Build(string rootDirectory, ImpactOptions options, ILogger logger)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(rootDirectory);
        ArgumentNullException.ThrowIfNull(options);

        var graph = new RoslynDependencyGraph(logger);
        var excluded = new HashSet<string>(options.ExcludedDirectories, StringComparer.OrdinalIgnoreCase);

        List<string> files = Directory
            .EnumerateFiles(rootDirectory, "*.cs", SearchOption.AllDirectories)
            .Where(path => !PathHasExcludedSegment(rootDirectory, path, excluded))
            .ToList();

        var trees = new List<(string RelativePath, CompilationUnitSyntax Root)>(files.Count);

        // Pass one: collect declarations, so pass two can resolve references against a complete
        // set of known type names.
        foreach (string file in files)
        {
            string relative = ToRelative(rootDirectory, file);

            try
            {
                SyntaxTree tree = CSharpSyntaxTree.ParseText(File.ReadAllText(file), path: file);
                var root = (CompilationUnitSyntax)tree.GetRoot();
                trees.Add((relative, root));
                graph.CollectDeclarations(relative, root, options);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                logger.LogWarning(ex, "Could not read {File}; it will be missing from the dependency graph", relative);
            }
        }

        // Pass two: every identifier matching a known type name becomes a dependency edge.
        foreach ((string relative, CompilationUnitSyntax root) in trees)
        {
            graph.CollectReferences(relative, root);
        }

        logger.LogInformation(
            "Dependency graph: {Files} file(s), {Types} type(s)", graph.FileCount, graph.AllTypes.Count);

        return graph;
    }

    /// <summary>The types declared in a file.</summary>
    /// <param name="filePath">Repository-relative path.</param>
    /// <returns>The declared type names, or empty when the file is unknown.</returns>
    public IReadOnlyCollection<string> TypesIn(string filePath) =>
        _typesByFile.TryGetValue(filePath, out HashSet<string>? types) ? types : [];

    /// <summary>
    /// Walks dependents transitively from a set of types, up to a depth limit.
    /// </summary>
    /// <param name="seedTypes">The changed types.</param>
    /// <param name="maxDepth">How many edges to follow.</param>
    /// <returns>Every type reachable by following "is depended on by" edges.</returns>
    public IReadOnlySet<string> TransitiveDependents(IEnumerable<string> seedTypes, int maxDepth)
    {
        ArgumentNullException.ThrowIfNull(seedTypes);

        var seen = new HashSet<string>(StringComparer.Ordinal);
        var frontier = new HashSet<string>(seedTypes, StringComparer.Ordinal);

        for (int depth = 0; depth < maxDepth && frontier.Count > 0; depth++)
        {
            var next = new HashSet<string>(StringComparer.Ordinal);

            foreach (string type in frontier)
            {
                if (!_dependents.TryGetValue(type, out HashSet<string>? dependents))
                {
                    continue;
                }

                foreach (string dependent in dependents)
                {
                    if (seen.Add(dependent))
                    {
                        next.Add(dependent);
                    }
                }
            }

            frontier = next;
        }

        return seen;
    }

    /// <summary>Finds the nodes for a set of type names.</summary>
    /// <param name="typeNames">Simple type names.</param>
    /// <returns>The matching nodes.</returns>
    public IReadOnlyList<TypeNode> Resolve(IEnumerable<string> typeNames)
    {
        ArgumentNullException.ThrowIfNull(typeNames);

        return typeNames
            .SelectMany(name => _typesByName.TryGetValue(name, out List<TypeNode>? nodes) ? nodes : [])
            .ToArray();
    }

    private void CollectDeclarations(string relativePath, CompilationUnitSyntax root, ImpactOptions options)
    {
        bool fileLooksLikeTest = LooksLikeTestFile(relativePath, options);

        foreach (BaseTypeDeclarationSyntax declaration in root.DescendantNodes().OfType<BaseTypeDeclarationSyntax>())
        {
            string name = declaration.Identifier.ValueText;
            string fullName = QualifiedName(declaration);

            // A type is a test type if its file looks like a test file, or the type itself carries
            // a test-shaped name, or it declares attributes that only test frameworks use.
            bool isTest = fileLooksLikeTest
                || name.EndsWith("Tests", StringComparison.Ordinal)
                || name.EndsWith("Test", StringComparison.Ordinal)
                || HasTestAttribute(declaration);

            var node = new TypeNode(name, fullName, relativePath, isTest);

            if (!_typesByName.TryGetValue(name, out List<TypeNode>? nodes))
            {
                nodes = [];
                _typesByName[name] = nodes;
            }

            nodes.Add(node);

            if (!_typesByFile.TryGetValue(relativePath, out HashSet<string>? fileTypes))
            {
                fileTypes = new HashSet<string>(StringComparer.Ordinal);
                _typesByFile[relativePath] = fileTypes;
            }

            fileTypes.Add(name);
        }
    }

    private void CollectReferences(string relativePath, CompilationUnitSyntax root)
    {
        if (!_typesByFile.TryGetValue(relativePath, out HashSet<string>? declaredHere))
        {
            return;
        }

        foreach (IdentifierNameSyntax identifier in root.DescendantNodes().OfType<IdentifierNameSyntax>())
        {
            string referenced = identifier.Identifier.ValueText;

            if (!_typesByName.ContainsKey(referenced) || declaredHere.Contains(referenced))
            {
                continue;
            }

            if (!_dependents.TryGetValue(referenced, out HashSet<string>? dependents))
            {
                dependents = new HashSet<string>(StringComparer.Ordinal);
                _dependents[referenced] = dependents;
            }

            foreach (string declaringType in declaredHere)
            {
                dependents.Add(declaringType);
            }
        }
    }

    private static bool HasTestAttribute(BaseTypeDeclarationSyntax declaration) => declaration
        .DescendantNodes()
        .OfType<AttributeSyntax>()
        .Select(a => a.Name.ToString())
        .Any(name =>
            name.Contains("Fact", StringComparison.Ordinal)
            || name.Contains("Theory", StringComparison.Ordinal)
            || name.Contains("TestFixture", StringComparison.Ordinal)
            || name.Contains("TestMethod", StringComparison.Ordinal)
            || name.Equals("Test", StringComparison.Ordinal));

    internal static bool LooksLikeTestFile(string relativePath, ImpactOptions options)
    {
        string fileName = Path.GetFileName(relativePath);

        // Case-sensitive on purpose. Matching "*Test.cs" case-insensitively also matches
        // "Contest.cs", "Latest.cs" and "Manifest.cs", which would classify ordinary source files
        // as test files — and a file wrongly believed to be a test is reported as its own test
        // impact, so the real tests covering it are never selected. C# type and file names are
        // PascalCase by convention, so requiring the exact case costs nothing and removes the
        // whole class of false positive.
        foreach (string pattern in options.TestFilePatterns)
        {
            if (FileSystemName.MatchesSimpleExpression(pattern, fileName, ignoreCase: false))
            {
                return true;
            }
        }

        string[] segments = relativePath.Split('/', '\\');
        return segments.Any(segment => options.TestDirectoryNames.Contains(segment, StringComparer.OrdinalIgnoreCase));
    }

    private static string QualifiedName(BaseTypeDeclarationSyntax declaration)
    {
        var parts = new List<string> { declaration.Identifier.ValueText };

        for (SyntaxNode? parent = declaration.Parent; parent is not null; parent = parent.Parent)
        {
            switch (parent)
            {
                case BaseTypeDeclarationSyntax outer:
                    parts.Insert(0, outer.Identifier.ValueText);
                    break;
                case BaseNamespaceDeclarationSyntax ns:
                    parts.Insert(0, ns.Name.ToString());
                    break;
                default:
                    break;
            }
        }

        return string.Join('.', parts);
    }

    private static bool PathHasExcludedSegment(string root, string path, HashSet<string> excluded)
    {
        string relative = ToRelative(root, path);
        return relative.Split('/', '\\').Any(excluded.Contains);
    }

    private static string ToRelative(string root, string path) =>
        Path.GetRelativePath(root, path).Replace('\\', '/');
}
