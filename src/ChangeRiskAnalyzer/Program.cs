using System.CommandLine;
using System.Globalization;
using System.Net.Http;
using ChangeRiskAnalyzer.Configuration;
using ChangeRiskAnalyzer.Git;
using ChangeRiskAnalyzer.Impact;
using ChangeRiskAnalyzer.Llm;
using ChangeRiskAnalyzer.Reporting;
using ChangeRiskAnalyzer.Risk;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Serilog;
using Serilog.Events;

namespace ChangeRiskAnalyzer;

/// <summary>
/// Entry point. Wires the CLI, builds the container and runs the analysis pipeline.
/// </summary>
internal static class Program
{
    /// <summary>Exit code returned when the risk threshold is breached.</summary>
    private const int RiskThresholdExitCode = 2;

    private static async Task<int> Main(string[] args)
    {
        var repositoryOption = new Option<DirectoryInfo>(
            aliases: ["--repo", "-r"],
            getDefaultValue: () => new DirectoryInfo(Directory.GetCurrentDirectory()),
            description: "Path to the Git repository to analyse.");

        var fromOption = new Option<string?>(
            aliases: ["--from", "-f"],
            description: "Base revision. Defaults to the parent of --to, i.e. what the head commit changed.");

        var toOption = new Option<string?>(
            aliases: ["--to", "-t"],
            description: "Head revision. Defaults to HEAD.");

        var markdownOption = new Option<FileInfo?>(
            aliases: ["--markdown", "-m"],
            description: "Write the Markdown report to this file. Defaults to stdout.");

        var jsonOption = new Option<FileInfo?>(
            aliases: ["--json", "-j"],
            description: "Write the machine-readable JSON report to this file.");

        var failOnRiskOption = new Option<int?>(
            name: "--fail-on-risk",
            description: "Exit with code 2 when any file scores at or above this value. Use to gate a pipeline.");

        var noLlmOption = new Option<bool>(
            name: "--no-llm",
            description: "Skip the LLM pass even when a provider is configured.");

        var verboseOption = new Option<bool>(
            aliases: ["--verbose", "-v"],
            description: "Log at debug level.");

        var root = new RootCommand(
            "Analyses a Git diff and reports which changes are risky and which tests actually need to run.")
        {
            repositoryOption,
            fromOption,
            toOption,
            markdownOption,
            jsonOption,
            failOnRiskOption,
            noLlmOption,
            verboseOption,
        };

        root.SetHandler(async context =>
        {
            var options = new RunOptions(
                context.ParseResult.GetValueForOption(repositoryOption)!,
                context.ParseResult.GetValueForOption(fromOption),
                context.ParseResult.GetValueForOption(toOption),
                context.ParseResult.GetValueForOption(markdownOption),
                context.ParseResult.GetValueForOption(jsonOption),
                context.ParseResult.GetValueForOption(failOnRiskOption),
                context.ParseResult.GetValueForOption(noLlmOption),
                context.ParseResult.GetValueForOption(verboseOption));

            context.ExitCode = await RunAsync(options, context.GetCancellationToken());
        });

        return await root.InvokeAsync(args);
    }

    private sealed record RunOptions(
        DirectoryInfo Repository,
        string? From,
        string? To,
        FileInfo? MarkdownPath,
        FileInfo? JsonPath,
        int? FailOnRisk,
        bool NoLlm,
        bool Verbose);

    private static async Task<int> RunAsync(RunOptions run, CancellationToken cancellationToken)
    {
        using ServiceProvider services = BuildServices(run);
        var logger = services.GetRequiredService<ILogger<AnalysisPipeline>>();

        try
        {
            string repositoryPath = run.Repository.FullName;

            using var git = new GitRepositoryReader(
                repositoryPath,
                services.GetRequiredService<IOptions<AnalyzerOptions>>(),
                services.GetRequiredService<ILogger<GitRepositoryReader>>());

            string root = git.WorkingDirectory.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);

            ChangeSet changes = git.ReadChanges(run.From, run.To);

            if (changes.Files.Count == 0)
            {
                logger.LogWarning("No files changed between the given revisions. Nothing to analyse.");
                await WriteOutputsAsync(run, EmptyReport(root, changes), cancellationToken);
                return 0;
            }

            AnalyzerOptions options = services.GetRequiredService<IOptions<AnalyzerOptions>>().Value;

            RoslynDependencyGraph graph = RoslynDependencyGraph.Build(
                root,
                options.Impact,
                services.GetRequiredService<ILogger<RoslynDependencyGraph>>());

            CoverageMap coverage = CoverageMap.Load(
                root,
                options.Impact,
                services.GetRequiredService<ILogger<CoverageMap>>());

            IReadOnlyDictionary<string, FileHistory> history = git.ReadHistory(changes.Files.Select(f => f.Path));

            ImpactResult impact = services.GetRequiredService<TestImpactMapper>().Map(changes, graph, coverage);

            IReadOnlyList<FileRisk> risks = services.GetRequiredService<RiskScorer>().Score(
                changes, history, graph, coverage, options.Impact.MaxTransitiveDepth);

            ILlmClient llm = run.NoLlm
                ? new NullLlmClient()
                : services.GetRequiredService<ILlmClient>();

            IReadOnlyList<string> uncovered = impact.Unmapped.Select(u => u.Path).ToArray();
            LlmAnalysis llmAnalysis = await llm.AnalyseAsync(changes.UnifiedDiff, uncovered, cancellationToken);

            AnalysisReport report = AnalysisReport.Create(
                root, changes, risks, impact, llmAnalysis, llm.Description);

            await WriteOutputsAsync(run, report, cancellationToken);

            if (run.FailOnRisk is { } threshold && report.MaxRiskScore >= threshold)
            {
                logger.LogError(
                    "Highest risk score {Score} is at or above the --fail-on-risk threshold of {Threshold}.",
                    report.MaxRiskScore,
                    threshold);

                return RiskThresholdExitCode;
            }

            return 0;
        }
        catch (Exception ex) when (ex is InvalidOperationException or IOException or UnauthorizedAccessException)
        {
            logger.LogError(ex, "Analysis failed");
            return 1;
        }
    }

    private static AnalysisReport EmptyReport(string root, ChangeSet changes) =>
        AnalysisReport.Create(
            root,
            changes,
            [],
            new ImpactResult([], [], CoverageAvailable: false),
            LlmAnalysis.Disabled,
            "not run (no changes)");

    private static async Task WriteOutputsAsync(RunOptions run, AnalysisReport report, CancellationToken token)
    {
        string markdown = ReportRenderer.ToMarkdown(report);

        if (run.MarkdownPath is null)
        {
            Console.Out.WriteLine(markdown);
        }
        else
        {
            EnsureDirectory(run.MarkdownPath);
            await File.WriteAllTextAsync(run.MarkdownPath.FullName, markdown, token);
        }

        if (run.JsonPath is not null)
        {
            EnsureDirectory(run.JsonPath);
            await File.WriteAllTextAsync(run.JsonPath.FullName, ReportRenderer.ToJson(report), token);
        }
    }

    private static void EnsureDirectory(FileInfo file)
    {
        if (file.Directory is { Exists: false } directory)
        {
            directory.Create();
        }
    }

    private static ServiceProvider BuildServices(RunOptions run)
    {
        IConfigurationRoot configuration = new ConfigurationBuilder()
            .SetBasePath(AppContext.BaseDirectory)
            .AddJsonFile("appsettings.json", optional: false)
            .AddJsonFile(Path.Combine(run.Repository.FullName, "cra.json"), optional: true)
            .AddJsonFile("appsettings.local.json", optional: true)
            .AddEnvironmentVariables("CRA__")
            .Build();

        var services = new ServiceCollection();
        services.AddSingleton<IConfiguration>(configuration);

        services
            .AddOptions<AnalyzerOptions>()
            .Bind(configuration.GetSection(AnalyzerOptions.SectionName));

        // Diagnostics go to stderr so that `cra ... > report.md` captures only the report.
        Serilog.Core.Logger serilog = new LoggerConfiguration()
            .MinimumLevel.Is(run.Verbose ? LogEventLevel.Debug : LogEventLevel.Information)
            .WriteTo.Console(
                standardErrorFromLevel: LogEventLevel.Verbose,
                outputTemplate: "[{Level:u3}] {Message:lj}{NewLine}{Exception}")
            .CreateLogger();

        services.AddLogging(builder =>
        {
            builder.ClearProviders();
            builder.AddSerilog(serilog, dispose: true);
        });

        services.AddSingleton<TestImpactMapper>();
        services.AddSingleton<RiskScorer>();

        services.AddHttpClient();
        services.AddSingleton<ILlmClient>(provider => new LlmClient(
            provider.GetRequiredService<IOptions<AnalyzerOptions>>(),
            provider.GetRequiredService<IHttpClientFactory>().CreateClient("llm"),
            provider.GetRequiredService<ILogger<LlmClient>>(),
            run.Repository.FullName));

        return services.BuildServiceProvider();
    }

    /// <summary>Log category for the top-level pipeline.</summary>
    internal sealed class AnalysisPipeline;
}
