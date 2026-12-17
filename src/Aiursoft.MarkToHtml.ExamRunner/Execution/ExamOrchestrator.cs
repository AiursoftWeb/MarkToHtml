using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using Aiursoft.AgentKit.Evaluator;
using Aiursoft.MarkToHtml.AgentExam;
using Aiursoft.MarkToHtml.ExamRunner.Configuration;
using Aiursoft.MarkToHtml.ExamRunner.Reporting;
using Aiursoft.MarkToHtml.ExamRunner.Transport;
using Aiursoft.MarkToHtml.Services.Agent;
using Newtonsoft.Json;

namespace Aiursoft.MarkToHtml.ExamRunner.Execution;

public sealed record ExamExecutionResult(
    int ExitCode,
    string OutputDirectory,
    SummaryReport Summary);

public sealed class ExamOrchestrator(
    Func<LoadedCandidate, ClaudeClient>? modelClientFactory = null,
    TimeProvider? timeProvider = null,
    Func<GitMetadata?>? gitMetadataProvider = null)
{
    private readonly Func<LoadedCandidate, ClaudeClient> _modelClientFactory =
        modelClientFactory ?? CreateCandidateClient;
    private readonly TimeProvider _timeProvider = timeProvider ?? TimeProvider.System;
    private readonly Func<GitMetadata?> _gitMetadataProvider =
        gitMetadataProvider ?? GitMetadataResolver.Resolve;

    public async Task<ExamExecutionResult> RunAsync(
        LoadedExamConfiguration loaded,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(loaded);
        var scenarios = BaselineScenarioLoader.Load(loaded.ScenarioPatterns);
        if (scenarios.Count == 0)
        {
            throw new InvalidOperationException("No exam scenarios were loaded.");
        }

        var scenarioHash = ComputeHash(JsonConvert.SerializeObject(scenarios));
        var startedAt = _timeProvider.GetUtcNow();
        var gitMetadata = _gitMetadataProvider();
        var outputDirectory = ReserveRunDirectory(loaded.OutputDirectory, startedAt, gitMetadata);
        var candidateSummaries = new List<CandidateSummary>();

        foreach (var loadedCandidate in loaded.Candidates)
        {
            var candidate = loadedCandidate.Candidate;
            if (candidate.StrategyId != "production")
            {
                throw new InvalidOperationException(
                    $"Strategy '{candidate.StrategyId}' is not registered. No fallback was applied.");
            }

            var promptHash = ComputeHash(loadedCandidate.SystemPrompt ?? string.Empty);
            var enabledToolSet = loadedCandidate.ResolvedTools.ToHashSet(StringComparer.Ordinal);
            var repetitionReports = new List<RepetitionReport>();

            for (var repetition = 1; repetition <= candidate.Repetitions; repetition++)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var cases = new List<EvaluationCaseResult>();
                var scenarioReports = new List<ScenarioReport>();

                foreach (var scenario in scenarios)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    var client = _modelClientFactory(loadedCandidate);
                    BaselineExamAttemptResult attempt;
                    try
                    {
                        attempt = await BaselineExamAdapter.RunAsync(
                            scenario,
                            new BaselineExamAttemptOptions
                            {
                                ModelClient = client,
                                EnabledToolNames = enabledToolSet,
                                SystemPromptOverride = loadedCandidate.SystemPrompt
                            },
                            cancellationToken);
                    }
                    finally
                    {
                        (client as IDisposable)?.Dispose();
                    }

                    var result = attempt.CaseResult;
                    cases.Add(result);
                    scenarioReports.Add(new ScenarioReport(
                        scenario.Id,
                        scenario.Name,
                        result.Valid,
                        result.Passed,
                        result.Score,
                        attempt.Elapsed.TotalSeconds,
                        result.Error,
                        result.Assertions.Select(a => new AssertionReport(a.Id, a.Dimension, a.Matched, a.Detail)).ToArray()));

                    Console.Error.WriteLine(
                        $"[{candidate.Id} #{repetition}] {scenario.Id}: {(result.Valid && result.Passed ? "PASS" : "FAIL")} " +
                        $"({result.Score:F1}, {result.Assertions.Count(a => a.Matched)}/{result.Assertions.Count} assertions, {attempt.Elapsed.TotalSeconds:F1}s)");
                }

                var score = EvaluationScoreCalculator.Calculate(cases, BaselineDimensions.Weights);
                var repReport = new RepetitionReport(
                    "1.0",
                    startedAt,
                    scenarioHash,
                    candidate.Id,
                    candidate.Model,
                    candidate.StrategyId,
                    promptHash,
                    loadedCandidate.ResolvedTools,
                    repetition,
                    score.Total,
                    score.Incomplete,
                    score.Dimensions.Select(d => new DimensionReport(d.Dimension, d.Score, d.Weight, d.Contribution)).ToArray(),
                    scenarioReports,
                    gitMetadata);
                repetitionReports.Add(repReport);

                var runDir = ExamConfigurationLoader.ResolveRelativePath(
                    outputDirectory,
                    Path.Combine(candidate.Id, $"repetition-{repetition}"),
                    "run directory");
                await ExamReportWriter.WriteRepetitionAsync(repReport, runDir, cancellationToken);
            }

            candidateSummaries.Add(BuildSummary(loadedCandidate, promptHash, repetitionReports));
        }

        var passed = candidateSummaries.All(summary =>
            summary.IncompleteRuns == 0 &&
            summary.Mean >= loaded.Configuration.FailBelow);
        var summaryReport = new SummaryReport(
            "1.0",
            startedAt,
            scenarioHash,
            loaded.Configuration.FailBelow,
            passed,
            candidateSummaries,
            gitMetadata);
        await ExamReportWriter.WriteSummaryAsync(summaryReport, outputDirectory, cancellationToken);

        return new ExamExecutionResult(passed ? 0 : 2, outputDirectory, summaryReport);
    }

    private static CandidateModelClient CreateCandidateClient(LoadedCandidate loaded) =>
        new(
            loaded.Candidate.Endpoint,
            loaded.Candidate.Model,
            loaded.Authentication,
            loaded.Credential,
            httpClient: null,
            loaded.Candidate.Temperature);

    private static CandidateSummary BuildSummary(
        LoadedCandidate loadedCandidate,
        string promptHash,
        IReadOnlyList<RepetitionReport> runs)
    {
        var totals = runs.Select(r => r.Total).ToArray();
        var mean = totals.Average();
        var variance = totals.Average(t => Math.Pow(t - mean, 2));

        var dimensions = BaselineDimensions.Weights.Keys
            .OrderBy(k => k, StringComparer.Ordinal)
            .Select(dim =>
            {
                var scores = runs.Select(r => r.Dimensions.Single(d => d.Dimension == dim)).ToArray();
                return new DimensionSummary(
                    dim,
                    scores.Average(s => s.Score),
                    scores.Average(s => s.Contribution));
            })
            .ToArray();

        return new CandidateSummary(
            loadedCandidate.Candidate.Id,
            loadedCandidate.Candidate.Model,
            loadedCandidate.Candidate.StrategyId,
            promptHash,
            loadedCandidate.ResolvedTools,
            runs.Count,
            mean,
            totals.Min(),
            totals.Max(),
            Math.Sqrt(variance),
            runs.Count(r => !r.Incomplete) / (double)runs.Count,
            runs.Count(r => r.Incomplete),
            runs.Sum(r => r.Scenarios.Count(s => !s.Valid)),
            dimensions);
    }

    private static string ReserveRunDirectory(
        string outputRoot,
        DateTimeOffset startedAt,
        GitMetadata? gitMetadata)
    {
        Directory.CreateDirectory(outputRoot);
        var timestamp = startedAt.UtcDateTime.ToString("yyyy-MM-dd-HHmmss", CultureInfo.InvariantCulture);
        var gitSuffix = GitMetadataResolver.FormatDirectorySuffix(gitMetadata);
        var baseName = gitSuffix != null ? $"{timestamp}-{gitSuffix}" : timestamp;
        var tempDir = Path.Combine(outputRoot, $".run-{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempDir);
        try
        {
            for (var suffix = 0; ; suffix++)
            {
                var candidateName = suffix == 0 ? baseName : $"{baseName}-{suffix:00}";
                var target = Path.Combine(outputRoot, candidateName);
                try
                {
                    Directory.Move(tempDir, target);
                    return target;
                }
                catch (IOException) when (Directory.Exists(target))
                {
                    // Another run already reserved this directory name.
                }
            }
        }
        finally
        {
            if (Directory.Exists(tempDir))
            {
                Directory.Delete(tempDir);
            }
        }
    }

    private static string ComputeHash(string value) =>
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(value))).ToLowerInvariant();
}
