namespace Aiursoft.MarkToHtml.Models.AgentViewModels;

public class ChatMessageViewModel
{
    public string Role { get; set; } = "unknown";
    public string? Content { get; set; }
    public List<ToolCallViewModel>? ToolCalls { get; set; }
    public string? ToolCallId { get; set; }
    public bool IsMeta { get; set; }
    public Guid? AdviceId { get; set; }
    public string? AdviceStatus { get; set; }
    public List<AgentCitationViewModel> Citations { get; set; } = [];
    public List<AgentProcessEventViewModel> ProcessEvents { get; set; } = [];
}

public class AgentCitationViewModel
{
    public string Label { get; set; } = string.Empty;
    public Guid DocumentId { get; set; }
    public string Title { get; set; } = string.Empty;
    public string Url { get; set; } = string.Empty;
    public string AccessLabel { get; set; } = string.Empty;
}

public class AgentProcessEventViewModel
{
    public string ToolName { get; set; } = string.Empty;
    public string Label { get; set; } = string.Empty;
    public string? Query { get; set; }
    public string Status { get; set; } = string.Empty;
    public int? ResultCount { get; set; }
    public List<AgentCitationViewModel> Citations { get; set; } = [];
}
