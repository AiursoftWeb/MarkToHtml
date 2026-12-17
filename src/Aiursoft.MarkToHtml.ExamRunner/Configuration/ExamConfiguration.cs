namespace Aiursoft.MarkToHtml.ExamRunner.Configuration;

public sealed record ExamConfiguration
{
    public string SchemaVersion { get; init; } = "1.0";
    public required string[] Scenarios { get; init; }
    public string OutputDirectory { get; init; } = "reports";
    public double FailBelow { get; init; } = 70;
    public required CandidateConfiguration[] Candidates { get; init; }
}

public sealed record CandidateConfiguration
{
    public required string Id { get; init; }
    public required string Endpoint { get; init; }
    public required string Model { get; init; }
    public string StrategyId { get; init; } = "production";
    public string? Prompt { get; init; }
    public string? PromptFile { get; init; }
    /// <summary>
    /// Optional explicit whitelist of tool names from ToolRegistry.
    /// When omitted (null), all registered production tools are enabled by default.
    /// </summary>
    public string[]? Tools { get; init; }
    public CandidateAuthentication Authentication { get; init; } = new();
    public int Repetitions { get; init; } = 1;
    public double? Temperature { get; init; }
}

public sealed record CandidateAuthentication
{
    public string Mode { get; init; } = "none";
    public string? EnvironmentVariable { get; init; }
}

public sealed record LoadedExamConfiguration(
    ExamConfiguration Configuration,
    IReadOnlyList<string> ScenarioPatterns,
    string OutputDirectory,
    IReadOnlyList<LoadedCandidate> Candidates);

public sealed record LoadedCandidate(
    CandidateConfiguration Candidate,
    IReadOnlyList<string> ResolvedTools,
    CandidateAuthentication Authentication,
    string? Credential,
    string? SystemPrompt);
