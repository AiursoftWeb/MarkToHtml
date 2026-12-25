namespace Aiursoft.MarkToHtml.Models.AgentViewModels;

public class AgentStatusViewModel
{
    public Guid ConversationId { get; set; }
    public Guid DocumentId { get; set; }
    public string? DocumentTitle { get; set; }
    public bool CanEditDocument { get; set; }
    public string State { get; set; } = string.Empty;
    public int Version { get; set; }
    public List<ChatMessageViewModel> Messages { get; set; } = [];
    public List<AdviceViewModel> PendingAdvice { get; set; } = [];
    public List<AgentProcessEventViewModel> ActiveProcessEvents { get; set; } = [];
    public List<AgentCitationViewModel> Citations { get; set; } = [];
    public string? UpdatedDocumentContent { get; set; }
    public string? ErrorMessage { get; set; }
    public string? StreamingText { get; set; }
}

public class AgentConversationSummaryViewModel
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

public class AdviceDecisionRequest
{
    public Guid? ConversationId { get; set; }
    public Guid? AdviceId { get; set; }
    public string? FullDocumentContent { get; set; }
}
