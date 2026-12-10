namespace Aiursoft.MarkToHtml.Services.Agent;

public class AgentCitation
{
    public string Label { get; set; } = string.Empty;
    public Guid DocumentId { get; set; }
    public string Title { get; set; } = string.Empty;
    public string Url { get; set; } = string.Empty;
    public string AccessLabel { get; set; } = string.Empty;
}

public class AgentProcessEvent
{
    public string ToolName { get; set; } = string.Empty;
    public string Label { get; set; } = string.Empty;
    public string? Query { get; set; }
    public string Status { get; set; } = "Running";
    public int? ResultCount { get; set; }
    public List<AgentCitation> Citations { get; set; } = [];
}

public class AgentConversationSummary
{
    public Guid ConversationId { get; set; }
    public string Title { get; set; } = string.Empty;
    public Guid DocumentId { get; set; }
    public string? DocumentTitle { get; set; }
    public bool CanEditDocument { get; set; }
    public string State { get; set; } = string.Empty;
    public int TurnCount { get; set; }
    public DateTime CreatedAt { get; set; }
    public DateTime LastActivity { get; set; }
}
