using Aiursoft.MarkToHtml.Entities;
using ModelContextProtocol.Server;

namespace Aiursoft.MarkToHtml.Services.Agent;

/// <summary>
/// Internal execution seam shared by the legacy service and future adapter handlers.
/// Not registered in DI. Callers own approval, trusted conversation context and error conversion.
/// Exceptions deliberately propagate to the caller's existing boundary.
/// </summary>
internal static class AgentToolExecution
{
    /// <summary>
    /// Execute only after the caller has approved this operation. In particular, ReplaceText
    /// must use this path, not DocumentEditTools (which only proposes an edit).
    /// The separate scope factory preserves the legacy persistence scope.
    /// </summary>
    internal static Task<string> ExecuteApprovedAsync(
        IServiceProvider services,
        IServiceScopeFactory persistenceScopes,
        McpServerTool tool,
        Dictionary<string, object?> args,
        AgentConversation conversation,
        Action? persistenceStarting = null) =>
        ExecuteApprovedAsync(services, persistenceScopes, tool, args, conversation,
            persistenceStarting, latestEditorContent: null, onConflict: null);

    internal static async Task<string> ExecuteApprovedAsync(
        IServiceProvider services,
        IServiceScopeFactory persistenceScopes,
        McpServerTool tool,
        Dictionary<string, object?> args,
        AgentConversation conversation,
        Action? persistenceStarting,
        string? latestEditorContent,
        Action<string>? onConflict)
    {
        if (!conversation.CanEditDocument)
        {
            return "Permission denied: this conversation is read-only.";
        }

        if (tool.ProtocolTool.Name == "ReplaceText" &&
            args.TryGetValue("oldString", out var oldObj) &&
            args.TryGetValue("newString", out var newObj))
        {
            var oldString = oldObj?.ToString() ?? "";
            var newString = newObj?.ToString() ?? "";

            if (latestEditorContent != null)
            {
                using var scope = persistenceScopes.CreateScope();
                var db = scope.ServiceProvider.GetService<TemplateDbContext>();
                MarkdownDocument? document = null;
                if (db != null && conversation.DocumentId != Guid.Empty)
                {
                    document = await db.MarkdownDocuments.FindAsync(conversation.DocumentId);
                }

                // Prefer latest live editor content if supplied by client, EXCEPT when it matches an older
                // server snapshot that was already superseded by a previously executed edit in this conversation
                // (e.g., rapid consecutive multi-advice approval before Monaco polls the updated text).
                var serverContent = document?.Content ?? conversation.DocumentContent;
                var useClientContent = true;
                var clientHash = AgentService.ComputeContentHash(latestEditorContent);
                var serverHash = AgentService.ComputeContentHash(serverContent);
                if (!string.Equals(clientHash, serverHash, StringComparison.Ordinal))
                {
                    lock (conversation.SyncRoot)
                    {
                        if (conversation.SupersededServerContentHashes.Contains(clientHash))
                        {
                            useClientContent = false;
                        }
                    }
                }

                var liveContent = useClientContent ? latestEditorContent : serverContent;
                var occurrences = AgentService.CountOccurrences(liveContent, oldString);
                if (occurrences == 1)
                {
                    var previousHash = AgentService.ComputeContentHash(liveContent);
                    var liveIndex = liveContent.IndexOf(oldString, StringComparison.Ordinal);
                    var updatedContent = liveContent[..liveIndex] +
                        newString +
                        liveContent[(liveIndex + oldString.Length)..];

                    lock (conversation.SyncRoot)
                    {
                        conversation.DocumentContent = updatedContent;
                    }

                    persistenceStarting?.Invoke();
                    if (document != null && db != null)
                    {
                        document.Content = updatedContent;
                        document.UpdatedAt = DateTime.UtcNow;
                        await db.SaveChangesAsync();
                    }

                    lock (conversation.SyncRoot)
                    {
                        conversation.SupersededServerContentHashes.Add(previousHash);
                        conversation.DocumentContent = updatedContent;
                        conversation.LastInjectedDocumentHash = AgentService.ComputeContentHash(updatedContent);
                        conversation.DocumentContentUpdated = true;
                        conversation.Version++;
                    }

                    return $"Document updated successfully. {oldString.Split('\n').Length} lines replaced with {newString.Split('\n').Length} lines.";
                }

                lock (conversation.SyncRoot)
                {
                    conversation.DocumentContent = liveContent;
                    conversation.Version++;
                }

                var conflictError = occurrences == 0
                    ? "Conflict: the target text was modified since this edit was proposed. Your latest edits were preserved; please re-read the document and propose an updated edit."
                    : $"Conflict: target text now appears {occurrences} times in the live document. Please propose a more specific edit.";
                onConflict?.Invoke(conflictError);
                return conflictError;
            }

            var previousContent = conversation.DocumentContent;
            var index = previousContent.IndexOf(oldString, StringComparison.Ordinal);
            if (index >= 0)
            {
                var previousHash = AgentService.ComputeContentHash(previousContent);
                var updatedContent = previousContent[..index] +
                    newString +
                    previousContent[(index + oldString.Length)..];
                conversation.DocumentContent = updatedContent;

                persistenceStarting?.Invoke();
                using var scope = persistenceScopes.CreateScope();
                var db = scope.ServiceProvider.GetRequiredService<TemplateDbContext>();
                var document = await db.MarkdownDocuments.FindAsync(conversation.DocumentId);
                if (document != null)
                {
                    document.Content = conversation.DocumentContent;
                    document.UpdatedAt = DateTime.UtcNow;
                    await db.SaveChangesAsync();
                }

                lock (conversation.SyncRoot)
                {
                    conversation.SupersededServerContentHashes.Add(previousHash);
                    conversation.LastInjectedDocumentHash = AgentService.ComputeContentHash(updatedContent);
                    conversation.DocumentContentUpdated = true;
                    conversation.Version++;
                }

                return $"Document updated successfully. {oldString.Split('\n').Length} lines replaced with {newString.Split('\n').Length} lines.";
            }

            return "Error: old_string not found in current document. The document may have been modified since the edit was proposed.";
        }

        return await ExecuteMcpAsync(services, tool, args, conversation);
    }

    internal static async Task<string> ExecuteMcpAsync(
        IServiceProvider services,
        McpServerTool tool,
        Dictionary<string, object?> args,
        AgentConversation conversation)
    {
        var (text, _, _) = await ExecuteMcpWithMetadataAsync(services, tool, args, conversation);
        return text;
    }

    internal static async Task<(string Result, List<AgentCitation> Citations, int? ResultCount)> ExecuteMcpWithMetadataAsync(
        IServiceProvider services,
        McpServerTool tool,
        Dictionary<string, object?> args,
        AgentConversation conversation)
    {
        using var scope = services.CreateScope();
        var currentUser = scope.ServiceProvider.GetRequiredService<CurrentUserService>();
        currentUser.UserId = conversation.UserId;
        currentUser.DocumentContent = conversation.DocumentContent;
        currentUser.DocumentId = conversation.DocumentId;
        currentUser.CanEditDocument = conversation.CanEditDocument;
        currentUser.IsPublicContextDocument = conversation.IsPublicContextDocument;
        currentUser.RegisterCitationCallback = conversation.RegisterCitation;
        currentUser.LastToolCitations.Clear();
        currentUser.LastToolResultCount = null;

        var jsonArgs = new Dictionary<string, System.Text.Json.JsonElement>();
        foreach (var (key, value) in args)
        {
            var sanitized = value is string s && s.Length == 0 ? null : value;
            var json = System.Text.Json.JsonSerializer.SerializeToElement(sanitized);
            jsonArgs[key] = json;
        }

        var requestParams = new ModelContextProtocol.Protocol.CallToolRequestParams
        {
            Name = tool.ProtocolTool.Name,
            Arguments = jsonArgs
        };
        var request = new RequestContext<ModelContextProtocol.Protocol.CallToolRequestParams>(
            server: NullMcpServer.Instance,
            jsonRpcRequest: new ModelContextProtocol.Protocol.JsonRpcRequest { Method = "tools/call" },
            parameters: requestParams)
        {
            Services = scope.ServiceProvider
        };

        var result = await tool.InvokeAsync(request);
        var textContent = result.Content.OfType<ModelContextProtocol.Protocol.TextContentBlock>().FirstOrDefault();
        var text = textContent?.Text ?? result.ToString() ?? "Tool executed.";
        return (text, [.. currentUser.LastToolCitations], currentUser.LastToolResultCount);
    }
}
