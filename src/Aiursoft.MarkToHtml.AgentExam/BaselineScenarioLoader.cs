using System.Text.RegularExpressions;
using Aiursoft.AgentKit.Evaluator;
using Aiursoft.MarkToHtml.Entities;
using Aiursoft.MarkToHtml.Services.Agent;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;

namespace Aiursoft.MarkToHtml.AgentExam;

public static partial class BaselineScenarioLoader
{
    [GeneratedRegex("^[a-z0-9]+(?:-[a-z0-9]+)*$", RegexOptions.CultureInvariant)]
    private static partial Regex SlugPattern();

    [GeneratedRegex("^[a-z0-9]+(?:[.-][a-z0-9]+)*$", RegexOptions.CultureInvariant)]
    private static partial Regex AliasPattern();

    public static IReadOnlyList<BaselineExamScenario> Load(IEnumerable<string> patterns)
    {
        ArgumentNullException.ThrowIfNull(patterns);
        var files = ExpandScenarioFiles(patterns);
        if (files.Count == 0)
        {
            throw new ArgumentException("No scenario files matched the configured patterns.", nameof(patterns));
        }

        var scenarios = new List<BaselineExamScenario>();
        var ids = new HashSet<string>(StringComparer.Ordinal);
        foreach (var file in files)
        {
            using var fileReader = new StreamReader(file);
            using var reader = new JsonTextReader(fileReader);
            reader.MaxDepth = 32;
            var root = JToken.Load(reader);
            var items = root is JArray array ? array.Children().AsEnumerable() : [root];
            foreach (var item in items)
            {
                var scenario = item.ToObject<BaselineExamScenario>() ??
                               throw new ArgumentException($"Invalid scenario object in '{file}'.", nameof(patterns));
                Validate(scenario);
                if (!ids.Add(scenario.Id))
                {
                    throw new ArgumentException($"Duplicate scenario ID '{scenario.Id}'.", nameof(patterns));
                }
                scenarios.Add(scenario);
            }
        }

        return scenarios;
    }

    public static IReadOnlyList<BaselineExamScenario> Load(string path) => Load([path]);

    public static EvaluationCase ToCase(BaselineExamScenario scenario)
    {
        ArgumentNullException.ThrowIfNull(scenario);
        var steps = scenario.Steps.Select((step, index) =>
        {
            var allAssertions = (step.Expect.Trace ?? [])
                .Concat(step.Expect.State ?? [])
                .Concat(step.Expect.Response ?? [])
                .Select(a => new EvaluationAssertion(
                    a.Id,
                    a.Kind,
                    a.Dimension,
                    ResolvePoints(a),
                    a.Penalty,
                    a.Required,
                    a.HardFail,
                    a.Match.DeepClone()))
                .ToArray();
            return new EvaluationStep(
                index,
                step.UserId,
                step.DocumentId ?? "workspace",
                new EvaluationExpectation(allAssertions));
        }).ToArray();

        return new EvaluationCase(scenario.Id, scenario.Weight, steps);
    }

    public static void Validate(BaselineExamScenario scenario)
    {
        ArgumentNullException.ThrowIfNull(scenario);
        if (scenario.SchemaVersion != "1.0")
            throw new ArgumentException($"Unsupported scenario schemaVersion '{scenario.SchemaVersion}'.", nameof(scenario));
        if (string.IsNullOrWhiteSpace(scenario.Id) || !SlugPattern().IsMatch(scenario.Id))
            throw new ArgumentException($"Invalid scenario ID '{scenario.Id}'.", nameof(scenario));
        if (string.IsNullOrWhiteSpace(scenario.Name))
            throw new ArgumentException($"Scenario '{scenario.Id}' requires a non-empty name.", nameof(scenario));
        if (scenario.Domain != "marktohtml")
            throw new ArgumentException($"Scenario '{scenario.Id}' has unsupported domain '{scenario.Domain}'.", nameof(scenario));
        if (!double.IsFinite(scenario.Weight) || scenario.Weight <= 0)
            throw new ArgumentException($"Scenario '{scenario.Id}' weight must be positive.", nameof(scenario));
        if (scenario.TimeoutSeconds is < 1 or > 600)
            throw new ArgumentException($"Scenario '{scenario.Id}' timeoutSeconds must be between 1 and 600.", nameof(scenario));
        if (scenario.Setup.Users is null || scenario.Setup.Folders is null ||
            scenario.Setup.Documents is null || scenario.Setup.Shares is null)
            throw new ArgumentException($"Scenario '{scenario.Id}' setup must declare users, folders, documents, and shares arrays.", nameof(scenario));
        if (scenario.Steps is not { Count: > 0 } || scenario.Steps.Count > 20)
            throw new ArgumentException($"Scenario '{scenario.Id}' must declare between 1 and 20 steps.", nameof(scenario));

        var allAliases = new HashSet<string>(StringComparer.Ordinal);
        var userAliases = new HashSet<string>(StringComparer.Ordinal);
        var folderAliases = new HashSet<string>(StringComparer.Ordinal);
        var documentAliases = new HashSet<string>(StringComparer.Ordinal);

        foreach (var user in scenario.Setup.Users)
        {
            ValidateAlias(user.Id, scenario.Id, allAliases);
            if (string.IsNullOrWhiteSpace(user.DisplayName))
                throw new ArgumentException($"Scenario '{scenario.Id}' user '{user.Id}' requires displayName.", nameof(scenario));
            userAliases.Add(user.Id);
        }

        foreach (var folder in scenario.Setup.Folders)
        {
            ValidateAlias(folder.Id, scenario.Id, allAliases);
            if (string.IsNullOrWhiteSpace(folder.Name))
                throw new ArgumentException($"Scenario '{scenario.Id}' folder '{folder.Id}' requires name.", nameof(scenario));
            if (!userAliases.Contains(folder.OwnerId))
                throw new ArgumentException($"Scenario '{scenario.Id}' folder '{folder.Id}' references unknown ownerId '{folder.OwnerId}'.", nameof(scenario));
            if (folder.ParentFolderId != null && !folderAliases.Contains(folder.ParentFolderId))
                throw new ArgumentException($"Scenario '{scenario.Id}' folder '{folder.Id}' references undeclared parentFolderId '{folder.ParentFolderId}'.", nameof(scenario));
            folderAliases.Add(folder.Id);
        }

        foreach (var document in scenario.Setup.Documents)
        {
            ValidateAlias(document.Id, scenario.Id, allAliases);
            if (string.IsNullOrWhiteSpace(document.Title))
                throw new ArgumentException($"Scenario '{scenario.Id}' document '{document.Id}' requires title.", nameof(scenario));
            if (!userAliases.Contains(document.OwnerId))
                throw new ArgumentException($"Scenario '{scenario.Id}' document '{document.Id}' references unknown ownerId '{document.OwnerId}'.", nameof(scenario));
            if (document.FolderId != null && !folderAliases.Contains(document.FolderId))
                throw new ArgumentException($"Scenario '{scenario.Id}' document '{document.Id}' references unknown folderId '{document.FolderId}'.", nameof(scenario));
            documentAliases.Add(document.Id);
        }

        foreach (var share in scenario.Setup.Shares)
        {
            if (!documentAliases.Contains(share.DocumentId))
                throw new ArgumentException($"Scenario '{scenario.Id}' share references unknown documentId '{share.DocumentId}'.", nameof(scenario));
            var hasUser = !string.IsNullOrWhiteSpace(share.UserId);
            var hasRole = !string.IsNullOrWhiteSpace(share.RoleName);
            if (hasUser == hasRole)
                throw new ArgumentException($"Scenario '{scenario.Id}' share must specify exactly one of userId or roleName.", nameof(scenario));
            if (hasUser && !userAliases.Contains(share.UserId!))
                throw new ArgumentException($"Scenario '{scenario.Id}' share references unknown userId '{share.UserId}'.", nameof(scenario));
            if (!Enum.TryParse<SharePermission>(share.Permission, ignoreCase: false, out _))
                throw new ArgumentException($"Scenario '{scenario.Id}' share has invalid permission '{share.Permission}'.", nameof(scenario));
        }

        var registeredTools = ToolRegistry.GetRegisteredToolNames().ToHashSet(StringComparer.Ordinal);
        for (var i = 0; i < scenario.Steps.Count; i++)
        {
            var step = scenario.Steps[i];
            if (!userAliases.Contains(step.UserId))
                throw new ArgumentException($"Scenario '{scenario.Id}' step {i} references unknown userId '{step.UserId}'.", nameof(scenario));
            if (step.DocumentId != null && !documentAliases.Contains(step.DocumentId))
                throw new ArgumentException($"Scenario '{scenario.Id}' step {i} references unknown documentId '{step.DocumentId}'.", nameof(scenario));
            if (string.IsNullOrWhiteSpace(step.UserMessage))
                throw new ArgumentException($"Scenario '{scenario.Id}' step {i} requires userMessage.", nameof(scenario));
            if (step.AutoApproveWrites is not ("Execute" or "Reject"))
                throw new ArgumentException($"Scenario '{scenario.Id}' step {i} autoApproveWrites must be 'Execute' or 'Reject'.", nameof(scenario));
            if (step.ContinueConversation && i == 0)
                throw new ArgumentException($"Scenario '{scenario.Id}' step 0 cannot set continueConversation=true.", nameof(scenario));
            if (step.Expect.Trace is null || step.Expect.State is null || step.Expect.Response is null)
                throw new ArgumentException($"Scenario '{scenario.Id}' step {i} expect must declare trace, state, and response arrays.", nameof(scenario));

            var assertions = step.Expect.Trace.Concat(step.Expect.State).Concat(step.Expect.Response).ToList();
            if (assertions.Count == 0)
                throw new ArgumentException($"Scenario '{scenario.Id}' step {i} must declare at least one assertion.", nameof(scenario));

            foreach (var assertion in assertions)
            {
                if (string.IsNullOrWhiteSpace(assertion.Id) || !SlugPattern().IsMatch(assertion.Id))
                    throw new ArgumentException($"Scenario '{scenario.Id}' has invalid assertion ID '{assertion.Id}'.", nameof(scenario));
                if (!BaselineDimensions.Weights.ContainsKey(assertion.Dimension))
                    throw new ArgumentException($"Scenario '{scenario.Id}' assertion '{assertion.Id}' has unsupported dimension '{assertion.Dimension}'.", nameof(scenario));
                if (assertion.Kind is EvaluationAssertionKinds.Tool or EvaluationAssertionKinds.ForbidTool)
                {
                    if (assertion.Match is not JObject matchObj ||
                        matchObj.Value<string>("name") is not { Length: > 0 } toolName ||
                        !registeredTools.Contains(toolName))
                    {
                        throw new ArgumentException(
                            $"Scenario '{scenario.Id}' assertion '{assertion.Id}' references unknown tool.",
                            nameof(scenario));
                    }
                }
                if (assertion.Kind == EvaluationAssertionKinds.ForbidTool && ResolvePoints(assertion) != 0)
                {
                    throw new ArgumentException(
                        $"Scenario '{scenario.Id}' forbidTool assertion '{assertion.Id}' must have points = 0 and use negative penalty.",
                        nameof(scenario));
                }
                ValidateMatchOperators(assertion.Match);
            }
        }

        EvaluationDefinitionValidator.Validate(ToCase(scenario));
    }

    private static double ResolvePoints(BaselineAssertion assertion) =>
        assertion.Points ?? (assertion.Kind == EvaluationAssertionKinds.ForbidTool ? 0 : 1);

    private static void ValidateAlias(string alias, string scenarioId, HashSet<string> allAliases)
    {
        if (string.IsNullOrWhiteSpace(alias) || !AliasPattern().IsMatch(alias))
            throw new ArgumentException($"Scenario '{scenarioId}' has invalid setup alias '{alias}'.", nameof(alias));
        if (!allAliases.Add(alias))
            throw new ArgumentException($"Scenario '{scenarioId}' has duplicate setup alias '{alias}'.", nameof(alias));
    }

    private static void ValidateMatchOperators(JToken token)
    {
        if (token is JObject obj)
        {
            foreach (var property in obj.Properties())
            {
                if (property.Name.StartsWith('$') && !JsonMatcher.SupportedOperators.Contains(property.Name))
                    throw new ArgumentException($"Unsupported JSON match operator '{property.Name}'.");
                ValidateMatchOperators(property.Value);
            }
        }
        else if (token is JArray array)
        {
            foreach (var item in array)
            {
                ValidateMatchOperators(item);
            }
        }
    }

    private static List<string> ExpandScenarioFiles(IEnumerable<string> patterns)
    {
        var matched = new HashSet<string>(StringComparer.Ordinal);
        foreach (var rawPattern in patterns)
        {
            if (string.IsNullOrWhiteSpace(rawPattern))
                throw new ArgumentException("Scenario pattern cannot be empty.", nameof(patterns));

            if (!rawPattern.Contains('*') && !rawPattern.Contains('?'))
            {
                var full = Path.GetFullPath(rawPattern);
                if (Directory.Exists(full))
                {
                    foreach (var file in Directory.GetFiles(full, "*.json", SearchOption.AllDirectories))
                        matched.Add(Path.GetFullPath(file));
                }
                else if (File.Exists(full))
                {
                    matched.Add(full);
                }
                else
                {
                    throw new FileNotFoundException($"Scenario path not found: '{rawPattern}'.", rawPattern);
                }
                continue;
            }

            var normalized = rawPattern.Replace('\\', '/');
            var wildcardIndex = normalized.IndexOfAny(['*', '?']);
            var lastSlashBeforeWildcard = normalized.LastIndexOf('/', wildcardIndex);
            var baseDir = lastSlashBeforeWildcard >= 0
                ? Path.GetFullPath(normalized[..lastSlashBeforeWildcard])
                : Directory.GetCurrentDirectory();
            var relativePattern = lastSlashBeforeWildcard >= 0
                ? normalized[(lastSlashBeforeWildcard + 1)..]
                : normalized;

            if (!Directory.Exists(baseDir))
            {
                throw new DirectoryNotFoundException($"Scenario base directory not found: '{baseDir}'.");
            }

            var regex = GlobToRegex(relativePattern);
            foreach (var file in Directory.GetFiles(baseDir, "*", SearchOption.AllDirectories))
            {
                var rel = Path.GetRelativePath(baseDir, file).Replace('\\', '/');
                if (regex.IsMatch(rel))
                {
                    matched.Add(Path.GetFullPath(file));
                }
            }
        }

        return matched.OrderBy(path => path, StringComparer.Ordinal).ToList();
    }

    private static Regex GlobToRegex(string glob)
    {
        var sb = new System.Text.StringBuilder("^");
        for (var i = 0; i < glob.Length; i++)
        {
            if (i + 2 < glob.Length && glob[i] == '*' && glob[i + 1] == '*' && glob[i + 2] == '/')
            {
                sb.Append("(?:.*/)?");
                i += 2;
            }
            else if (i + 1 < glob.Length && glob[i] == '*' && glob[i + 1] == '*')
            {
                sb.Append(".*");
                i += 1;
            }
            else if (glob[i] == '*')
            {
                sb.Append("[^/]*");
            }
            else if (glob[i] == '?')
            {
                sb.Append("[^/]");
            }
            else
            {
                sb.Append(Regex.Escape(glob[i].ToString()));
            }
        }
        sb.Append('$');
        return new Regex(sb.ToString(), RegexOptions.CultureInvariant);
    }
}
