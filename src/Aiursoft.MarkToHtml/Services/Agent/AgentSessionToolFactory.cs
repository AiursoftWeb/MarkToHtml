using Aiursoft.AgentKit;
using Newtonsoft.Json.Linq;

namespace Aiursoft.MarkToHtml.Services.Agent;

/// <summary>
/// Real tool bindings for canonical sessions. Supply a
/// long-lived scope factory and trusted conversation, never a request-scoped provider.
/// The session facade and BoundedAgentRunner gate approval before dispatching write handlers.
/// Legacy business errors and read exceptions remain string outputs (JValue), so
/// runner Succeeded means dispatch returned, NOT business success. Write exceptions
/// propagate to the runner as Failed; optional session feedback records safe stage/recovery
/// information, never raw exception details. This factory does not project Advice.
/// </summary>
internal static class AgentSessionToolFactory
{
    internal static IReadOnlyList<IAgentTool> Create(IServiceScopeFactory scopes,
        AgentConversation conversation, ToolRegistry registry, AgentToolResultMapper? feedback = null,
        Func<string?>? getLatestEditorContent = null,
        Action<AgentProcessEvent, List<AgentCitation>>? onReadToolCompleted = null,
        IReadOnlySet<string>? enabledToolNames = null)
    {
        ArgumentNullException.ThrowIfNull(scopes);
        ArgumentNullException.ThrowIfNull(conversation);
        ArgumentNullException.ThrowIfNull(registry);

        return registry.AllTools
            .Where(tool => AgentService.IsToolAvailableForConversation(registry, conversation, tool.ProtocolTool.Name) &&
                           (enabledToolNames == null || enabledToolNames.Contains(tool.ProtocolTool.Name)))
            .Select(tool =>
            {
                var isWrite = registry.IsWriteTool(tool.ProtocolTool.Name);
                async ValueTask<string> Execute(JToken arguments, CancellationToken cancellationToken)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    var persistenceStarted = false;
                    var args = arguments.ToObject<Dictionary<string, object?>>() ?? new();
                    AgentProcessEvent? processEvent = null;
                    if (!isWrite)
                    {
                        processEvent = AgentService.CreateProcessEvent(tool.ProtocolTool.Name, args);
                        lock (conversation.SyncRoot)
                        {
                            conversation.ActiveProcessEvents.Add(processEvent);
                            conversation.Version++;
                        }
                    }

                    try
                    {
                        // Keep this provider alive across the await. The execution helper owns
                        // its nested MCP/persistence scopes; no provider is retained by the session.
                        using var scope = scopes.CreateScope();
                        if (isWrite)
                        {
                            return await AgentToolExecution.ExecuteApprovedAsync(
                                scope.ServiceProvider,
                                scopes,
                                tool,
                                args,
                                conversation,
                                () => persistenceStarted = true,
                                getLatestEditorContent?.Invoke(),
                                conflict => feedback?.RecordWriteConflict(tool.ProtocolTool.Name, conflict));
                        }

                        var (toolResult, toolCitations, resultCount) =
                            await AgentToolExecution.ExecuteMcpWithMetadataAsync(scope.ServiceProvider, tool, args, conversation);
                        if (processEvent != null)
                        {
                            processEvent.Status = "Completed";
                            processEvent.ResultCount = resultCount;
                            processEvent.Citations = toolCitations;
                            lock (conversation.SyncRoot) conversation.Version++;
                            onReadToolCompleted?.Invoke(processEvent, toolCitations);
                        }
                        return toolResult;
                    }
                    catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
                    {
                        throw;
                    }
                    catch (Exception) when (isWrite)
                    {
                        feedback?.RecordWriteFailure(tool.ProtocolTool.Name, persistenceStarted);
                        throw;
                    }
                    catch (Exception ex) when (!isWrite)
                    {
                        if (processEvent != null)
                        {
                            processEvent.Status = "Failed";
                            lock (conversation.SyncRoot) conversation.Version++;
                            onReadToolCompleted?.Invoke(processEvent, []);
                        }
                        return $"Error executing {tool.ProtocolTool.Name}: {ex.Message}";
                    }
                }

                return (IAgentTool)(isWrite
                    ? AgentToolAdapter.ForApprovedWrite(tool, Execute)
                    : AgentToolAdapter.ForReadOnly(tool, Execute));
            }).ToArray();
    }
}
