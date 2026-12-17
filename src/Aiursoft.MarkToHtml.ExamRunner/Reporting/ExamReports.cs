using Aiursoft.MarkToHtml.ExamRunner.Execution;

namespace Aiursoft.MarkToHtml.ExamRunner.Reporting;

public sealed record AssertionReport(
    string Id,
    string Dimension,
    bool Matched,
    string? Detail);

public sealed record ScenarioReport(
    string Id,
    string Name,
    bool Valid,
    bool Passed,
    double Score,
    double ElapsedSeconds,
    string? Error,
    IReadOnlyList<AssertionReport> Assertions);

public sealed record DimensionReport(
    string Dimension,
    double Score,
    double Weight,
    double Contribution);

public sealed record RepetitionReport(
    string SchemaVersion,
    DateTimeOffset StartedAt,
    string ScenarioHash,
    string CandidateId,
    string Model,
    string StrategyId,
    string PromptHash,
    IReadOnlyList<string> EnabledTools,
    int Repetition,
    double Total,
    bool Incomplete,
    IReadOnlyList<DimensionReport> Dimensions,
    IReadOnlyList<ScenarioReport> Scenarios,
    GitMetadata? Git);

public sealed record DimensionSummary(
    string Dimension,
    double MeanScore,
    double MeanContribution);

public sealed record CandidateSummary(
    string Id,
    string Model,
    string StrategyId,
    string PromptHash,
    IReadOnlyList<string> EnabledTools,
    int Repetitions,
    double Mean,
    double Minimum,
    double Maximum,
    double StandardDeviation,
    double CompletionRate,
    int IncompleteRuns,
    int InvalidScenarios,
    IReadOnlyList<DimensionSummary> Dimensions);

public sealed record SummaryReport(
    string SchemaVersion,
    DateTimeOffset StartedAt,
    string ScenarioHash,
    double FailBelow,
    bool Passed,
    IReadOnlyList<CandidateSummary> Candidates,
    GitMetadata? Git);
