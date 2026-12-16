using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;
using Aiursoft.MarkToHtml.Services.Agent;

namespace Aiursoft.MarkToHtml.ExamRunner.Configuration;

public static partial class ExamConfigurationLoader
{
    private static readonly JsonSerializerOptions Options = new(JsonSerializerDefaults.Web)
    {
        AllowTrailingCommas = true,
        ReadCommentHandling = JsonCommentHandling.Skip,
        UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow
    };

    [GeneratedRegex("^[a-z0-9]+(?:-[a-z0-9]+)*$", RegexOptions.CultureInvariant)]
    private static partial Regex CandidateIdPattern();

    public static async Task<LoadedExamConfiguration> LoadAsync(
        string path,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(path);
        var configurationPath = Path.GetFullPath(path);
        var configurationDirectory = Path.GetDirectoryName(configurationPath) ??
            throw new InvalidOperationException("Configuration path has no parent directory.");
        var json = await File.ReadAllTextAsync(configurationPath, cancellationToken);
        var configuration = JsonSerializer.Deserialize<ExamConfiguration>(json, Options) ??
            throw new InvalidOperationException("Configuration is empty.");
        ValidateConfiguration(configuration);

        var scenarioPatterns = configuration.Scenarios
            .Select(pattern => ResolveRelativePath(configurationDirectory, pattern, "scenario path"))
            .ToArray();
        var outputDirectory = ResolveRelativePath(
            configurationDirectory,
            configuration.OutputDirectory,
            "output directory");

        var candidates = new List<LoadedCandidate>();
        foreach (var candidate in configuration.Candidates)
        {
            string? prompt = candidate.Prompt;
            if (candidate.PromptFile != null)
            {
                var promptPath = ResolveRelativePath(
                    configurationDirectory,
                    candidate.PromptFile,
                    $"candidate '{candidate.Id}' prompt file");
                prompt = await File.ReadAllTextAsync(promptPath, cancellationToken);
            }

            var resolvedTools = ResolveAndValidateTools(candidate);
            var credential = ResolveCredential(candidate.Id, candidate.Authentication);
            candidates.Add(new LoadedCandidate(
                candidate,
                resolvedTools,
                candidate.Authentication,
                credential,
                prompt));
        }

        return new LoadedExamConfiguration(
            configuration,
            scenarioPatterns,
            outputDirectory,
            candidates);
    }

    private static void ValidateConfiguration(ExamConfiguration configuration)
    {
        if (configuration.SchemaVersion != "1.0")
        {
            throw new InvalidOperationException(
                $"Unsupported configuration schemaVersion '{configuration.SchemaVersion}'.");
        }
        if (configuration.Scenarios is not { Length: > 0 })
        {
            throw new InvalidOperationException("At least one scenario path is required.");
        }
        if (configuration.Scenarios.Any(string.IsNullOrWhiteSpace))
        {
            throw new InvalidOperationException("Scenario paths cannot be empty.");
        }
        if (string.IsNullOrWhiteSpace(configuration.OutputDirectory))
        {
            throw new InvalidOperationException("outputDirectory is required.");
        }
        if (!double.IsFinite(configuration.FailBelow) || configuration.FailBelow is < 0 or > 100)
        {
            throw new InvalidOperationException("failBelow must be between 0 and 100.");
        }
        if (configuration.Candidates is not { Length: > 0 })
        {
            throw new InvalidOperationException("At least one candidate is required.");
        }

        var duplicate = configuration.Candidates
            .GroupBy(candidate => candidate.Id, StringComparer.Ordinal)
            .FirstOrDefault(group => group.Count() > 1);
        if (duplicate != null)
        {
            throw new InvalidOperationException($"Duplicate candidate id '{duplicate.Key}'.");
        }

        foreach (var candidate in configuration.Candidates)
        {
            if (string.IsNullOrWhiteSpace(candidate.Id) || !CandidateIdPattern().IsMatch(candidate.Id))
            {
                throw new InvalidOperationException($"Invalid candidate id '{candidate.Id}'.");
            }
            if (string.IsNullOrWhiteSpace(candidate.Model))
            {
                throw new InvalidOperationException($"Candidate '{candidate.Id}' model is required.");
            }
            if (!Uri.TryCreate(candidate.Endpoint, UriKind.Absolute, out var endpoint) ||
                endpoint.Scheme is not ("http" or "https") ||
                !string.IsNullOrEmpty(endpoint.UserInfo) ||
                endpoint.Fragment.Length > 0)
            {
                throw new InvalidOperationException($"Candidate '{candidate.Id}' endpoint must be an absolute HTTP or HTTPS URL.");
            }
            if (candidate.Repetitions is < 1 or > 20)
            {
                throw new InvalidOperationException($"Candidate '{candidate.Id}' repetitions must be between 1 and 20.");
            }
            if (candidate.Temperature.HasValue && (!double.IsFinite(candidate.Temperature.Value) || candidate.Temperature.Value is < 0 or > 1))
            {
                throw new InvalidOperationException($"Candidate '{candidate.Id}' temperature must be between 0 and 1.");
            }
            if (candidate.Prompt != null && string.IsNullOrWhiteSpace(candidate.Prompt))
            {
                throw new InvalidOperationException($"Candidate '{candidate.Id}' prompt cannot be empty.");
            }
            if (candidate.PromptFile != null && string.IsNullOrWhiteSpace(candidate.PromptFile))
            {
                throw new InvalidOperationException($"Candidate '{candidate.Id}' promptFile cannot be empty.");
            }
            if (candidate.Prompt != null && candidate.PromptFile != null)
            {
                throw new InvalidOperationException($"Candidate '{candidate.Id}' cannot set both prompt and promptFile.");
            }
        }
    }

    private static IReadOnlyList<string> ResolveAndValidateTools(CandidateConfiguration candidate)
    {
        var registered = ToolRegistry.GetRegisteredToolNames();
        // Default: enable all registered production tools when "tools" is omitted.
        if (candidate.Tools is null)
        {
            return registered;
        }

        if (candidate.Tools.Length == 0)
        {
            throw new InvalidOperationException(
                $"Candidate '{candidate.Id}' tools cannot be an empty array. Omit 'tools' to enable all tools by default.");
        }

        var registeredSet = registered.ToHashSet(StringComparer.Ordinal);
        var selected = new HashSet<string>(StringComparer.Ordinal);
        foreach (var tool in candidate.Tools)
        {
            if (string.IsNullOrWhiteSpace(tool))
            {
                throw new InvalidOperationException(
                    $"Candidate '{candidate.Id}' tools contains an empty tool name.");
            }
            if (!selected.Add(tool))
            {
                throw new InvalidOperationException(
                    $"Candidate '{candidate.Id}' tools contains duplicate tool '{tool}'.");
            }
            if (!registeredSet.Contains(tool))
            {
                throw new InvalidOperationException(
                    $"Candidate '{candidate.Id}' tools contains unknown tool '{tool}'.");
            }
        }

        return candidate.Tools.ToArray();
    }

    private static string? ResolveCredential(
        string candidateId,
        CandidateAuthentication authentication)
    {
        var mode = authentication.Mode;
        if (mode is not ("none" or "apiKey" or "bearer"))
        {
            throw new InvalidOperationException(
                $"Candidate '{candidateId}' authentication mode must be none, apiKey or bearer.");
        }
        if (mode == "none")
        {
            if (authentication.EnvironmentVariable != null)
            {
                throw new InvalidOperationException(
                    $"Candidate '{candidateId}' cannot set an authentication environment variable in none mode.");
            }
            return null;
        }
        if (string.IsNullOrWhiteSpace(authentication.EnvironmentVariable))
        {
            throw new InvalidOperationException(
                $"Candidate '{candidateId}' authentication environmentVariable is required.");
        }
        var credential = Environment.GetEnvironmentVariable(authentication.EnvironmentVariable);
        if (string.IsNullOrWhiteSpace(credential))
        {
            throw new InvalidOperationException(
                $"Candidate '{candidateId}' authentication environment variable '{authentication.EnvironmentVariable}' is not set.");
        }
        return credential;
    }

    internal static string ResolveRelativePath(
        string rootDirectory,
        string value,
        string field)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            throw new InvalidOperationException($"{field} is required.");
        }
        if (Path.IsPathRooted(value))
        {
            throw new InvalidOperationException($"{field} must be relative to the configuration file.");
        }
        var basePath = Path.GetFullPath(rootDirectory);
        var full = Path.GetFullPath(Path.Combine(basePath, value));
        var normalizedBase = basePath.TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar;
        if (!full.StartsWith(normalizedBase, StringComparison.Ordinal) &&
            !string.Equals(full, basePath, StringComparison.Ordinal))
        {
            throw new InvalidOperationException($"{field} must remain inside the configuration directory.");
        }
        return full;
    }
}
