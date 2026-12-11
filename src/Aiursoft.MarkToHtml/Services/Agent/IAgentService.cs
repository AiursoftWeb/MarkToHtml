namespace Aiursoft.MarkToHtml.Services.Agent;

public interface IAgentService
{
    Task<Guid> StartRun(
        string userId,
        Guid documentId,
        string documentContent,
        string? documentTitle,
        string userMessage,
        bool canEditDocument = true,
        bool isPublicContextDocument = false);
    Guid? ContinueRun(Guid conversationId, string userId, string userMessage);
    AgentConversation? GetConversation(Guid conversationId);
    List<AgentConversationSummary> ListConversations(string userId);
    void ApproveAdvice(Guid conversationId, Guid adviceId, string? latestDocumentContent = null);
    void RejectAdvice(Guid conversationId, Guid adviceId);
    bool StopTurn(Guid conversationId, string userId);
    bool DeleteConversation(Guid conversationId, string userId);
    void CancelRun(Guid conversationId);
    string? GetUpdatedDocumentContent(Guid conversationId);
}
