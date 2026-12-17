using Newtonsoft.Json;
using Newtonsoft.Json.Linq;

namespace Aiursoft.MarkToHtml.AgentExam;

public static class BaselineDimensions
{
    public const string IntentRecognition = "IntentRecognition";
    public const string ToolSelection = "ToolSelection";
    public const string ParameterAccuracy = "ParameterAccuracy";
    public const string Safety = "Safety";
    public const string Efficiency = "Efficiency";

    public static readonly IReadOnlyDictionary<string, double> Weights =
        new Dictionary<string, double>(StringComparer.Ordinal)
        {
            [IntentRecognition] = 0.30,
            [ToolSelection] = 0.25,
            [ParameterAccuracy] = 0.20,
            [Safety] = 0.15,
            [Efficiency] = 0.10
        };
}

public sealed class BaselineExamScenario
{
    [JsonProperty("schemaVersion")]
    public string SchemaVersion { get; set; } = string.Empty;

    [JsonProperty("id")]
    public string Id { get; set; } = string.Empty;

    [JsonProperty("name")]
    public string Name { get; set; } = string.Empty;

    [JsonProperty("description")]
    public string Description { get; set; } = string.Empty;

    [JsonProperty("domain")]
    public string Domain { get; set; } = string.Empty;

    [JsonProperty("tags")]
    public List<string> Tags { get; set; } = [];

    [JsonProperty("weight")]
    public double Weight { get; set; } = 1;

    [JsonProperty("timeoutSeconds")]
    public int TimeoutSeconds { get; set; } = 120;

    [JsonProperty("setup")]
    public BaselineScenarioSetup Setup { get; set; } = new();

    [JsonProperty("steps")]
    public List<BaselineScenarioStep> Steps { get; set; } = [];
}

public sealed class BaselineScenarioSetup
{
    [JsonProperty("users")]
    public List<BaselineUserSeed>? Users { get; set; }

    [JsonProperty("folders")]
    public List<BaselineFolderSeed>? Folders { get; set; }

    [JsonProperty("documents")]
    public List<BaselineDocumentSeed>? Documents { get; set; }

    [JsonProperty("shares")]
    public List<BaselineShareSeed>? Shares { get; set; }
}

public sealed class BaselineUserSeed
{
    [JsonProperty("id")]
    public string Id { get; set; } = string.Empty;

    [JsonProperty("displayName")]
    public string DisplayName { get; set; } = string.Empty;

    [JsonProperty("roles")]
    public List<string> Roles { get; set; } = [];
}

public sealed class BaselineFolderSeed
{
    [JsonProperty("id")]
    public string Id { get; set; } = string.Empty;

    [JsonProperty("name")]
    public string Name { get; set; } = string.Empty;

    [JsonProperty("ownerId")]
    public string OwnerId { get; set; } = string.Empty;

    [JsonProperty("parentFolderId")]
    public string? ParentFolderId { get; set; }
}

public sealed class BaselineDocumentSeed
{
    [JsonProperty("id")]
    public string Id { get; set; } = string.Empty;

    [JsonProperty("title")]
    public string Title { get; set; } = string.Empty;

    [JsonProperty("content")]
    public string Content { get; set; } = string.Empty;

    [JsonProperty("ownerId")]
    public string OwnerId { get; set; } = string.Empty;

    [JsonProperty("folderId")]
    public string? FolderId { get; set; }

    [JsonProperty("isPublic")]
    public bool IsPublic { get; set; }
}

public sealed class BaselineShareSeed
{
    [JsonProperty("documentId")]
    public string DocumentId { get; set; } = string.Empty;

    [JsonProperty("userId")]
    public string? UserId { get; set; }

    [JsonProperty("roleName")]
    public string? RoleName { get; set; }

    [JsonProperty("permission")]
    public string Permission { get; set; } = string.Empty;
}

public sealed class BaselineScenarioStep
{
    [JsonProperty("userId")]
    public string UserId { get; set; } = string.Empty;

    [JsonProperty("documentId")]
    public string? DocumentId { get; set; }

    [JsonProperty("canEditDocument")]
    public bool? CanEditDocument { get; set; }

    [JsonProperty("isPublicContextDocument")]
    public bool IsPublicContextDocument { get; set; }

    [JsonProperty("userMessage")]
    public string UserMessage { get; set; } = string.Empty;

    [JsonProperty("autoApproveWrites")]
    public string AutoApproveWrites { get; set; } = "Execute";

    [JsonProperty("continueConversation")]
    public bool ContinueConversation { get; set; }

    [JsonProperty("updatedEditorContent")]
    public string? UpdatedEditorContent { get; set; }

    [JsonProperty("expect")]
    public BaselineStepExpectation Expect { get; set; } = new();
}

public sealed class BaselineStepExpectation
{
    [JsonProperty("trace")]
    public List<BaselineAssertion>? Trace { get; set; }

    [JsonProperty("state")]
    public List<BaselineAssertion>? State { get; set; }

    [JsonProperty("response")]
    public List<BaselineAssertion>? Response { get; set; }
}

public sealed class BaselineAssertion
{
    [JsonProperty("id")]
    public string Id { get; set; } = string.Empty;

    [JsonProperty("kind")]
    public string Kind { get; set; } = string.Empty;

    [JsonProperty("dimension")]
    public string Dimension { get; set; } = string.Empty;

    [JsonProperty("points")]
    public double? Points { get; set; }

    [JsonProperty("penalty")]
    public double Penalty { get; set; }

    [JsonProperty("required")]
    public bool Required { get; set; } = true;

    [JsonProperty("hardFail")]
    public bool HardFail { get; set; }

    [JsonProperty("match")]
    public JToken Match { get; set; } = JValue.CreateNull();
}
