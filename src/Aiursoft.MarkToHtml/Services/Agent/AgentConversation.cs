#pragma warning disable IDE0052 // PendingAdviceIds is used externally by AgentService
using System.Text.Json.Serialization;

namespace Aiursoft.MarkToHtml.Services.Agent;

public class AgentConversation
{
    public Guid Id { get; init; } = Guid.NewGuid();
    public string UserId { get; init; } = string.Empty;
    public Guid DocumentId { get; init; }
    public string DocumentContent { get; set; } = string.Empty;
    public string? DocumentTitle { get; set; }
    /// <summary>
    /// Whether write tools (such as ReplaceText) are permitted in this conversation.
    /// Defaults to true for direct construction compatibility; StartRun sets it explicitly from DocumentAccessService.
    /// </summary>
    public bool CanEditDocument { get; set; } = true;
    /// <summary>
    /// True when the active context document was opened solely via its public link (not owned or directly shared).
    /// Allows reading that active document while keeping workspace search strictly scoped to own + shared documents.
    /// </summary>
    public bool IsPublicContextDocument { get; init; }
    public AgentState State { get; set; } = AgentState.Thinking;
    public List<ToolMessagesItem> Messages { get; set; } = [];
    private readonly List<Guid> _pendingAdviceIds = [];
    public List<Guid> PendingAdviceIds
    {
        get => _pendingAdviceIds;
        set { _pendingAdviceIds.Clear(); _pendingAdviceIds.AddRange(value); }
    }
    public List<AgentCitation> Citations { get; } = [];
    public List<AgentProcessEvent> ActiveProcessEvents { get; } = [];
    public DateTime CreatedAt { get; init; } = DateTime.UtcNow;
    public DateTime LastActivity { get; set; } = DateTime.UtcNow;
    public string? ErrorMessage { get; set; }
    public int LoopCount { get; set; }
    public int Version { get; set; }
    public string? LastInjectedDocumentHash { get; set; }
    /// <summary>Set to true when document content is modified (e.g. after approved edit). Reset after UI picks it up.</summary>
    public bool DocumentContentUpdated { get; set; }

    [JsonIgnore]
    [Newtonsoft.Json.JsonIgnore]
    public object SyncRoot { get; } = new();

    /// <summary>
    /// Serializes approved advice execution within the same conversation so rapid multi-advice approvals
    /// never race against the database or clobber each other.
    /// </summary>
    [JsonIgnore]
    [Newtonsoft.Json.JsonIgnore]
    public SemaphoreSlim AdviceExecutionLock { get; } = new(1, 1);

    /// <summary>
    /// SHA-256 hashes of prior document snapshots already superseded by an executed server-side edit.
    /// Used to ignore stale client editor snapshots sent when approving multiple advices back-to-back.
    /// </summary>
    [JsonIgnore]
    [Newtonsoft.Json.JsonIgnore]
    public HashSet<string> SupersededServerContentHashes { get; } = new(StringComparer.Ordinal);

    [JsonIgnore]
    [Newtonsoft.Json.JsonIgnore]
    public CancellationTokenSource? ActiveTurnCts { get; set; }

    public AgentCitation RegisterCitation(Guid documentId, string title, string url, string accessLabel)
    {
        lock (SyncRoot)
        {
            var existing = Citations.FirstOrDefault(c => c.DocumentId == documentId);
            if (existing != null)
                return existing;

            var citation = new AgentCitation
            {
                Label = $"D{Citations.Count + 1}",
                DocumentId = documentId,
                Title = string.IsNullOrWhiteSpace(title) ? "Untitled Document" : title,
                Url = url,
                AccessLabel = accessLabel
            };
            Citations.Add(citation);
            return citation;
        }
    }
}

public enum AgentState
{
    Thinking,
    AwaitingApproval,
    Completed,
    Cancelled,
    Error
}
