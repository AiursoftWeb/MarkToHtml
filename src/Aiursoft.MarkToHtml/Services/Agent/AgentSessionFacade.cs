using Aiursoft.AgentKit;
using Aiursoft.AgentKit.AgentRunner;
using Aiursoft.AgentKit.Messages;

namespace Aiursoft.MarkToHtml.Services.Agent;

/// <summary>
/// Canonical session execution and UI/Advice projection for production and evaluator callers.
/// Callers authorize the owned conversation before execution or snapshots. One facade owns
/// one trusted conversation. Completed initial history is imported lossily once; mutable UI
/// history and Advice arguments are never replayed. Continuations receive fresh ten-step budgets.
/// Queue reservations bind approval decisions under the same gate as dispatch and projection.
/// Removal-only cancellation is handled by the owning service, not in-flight cancellation.
/// </summary>
public sealed class AgentSessionFacade
{
    private const int MaxIterations = 10;
    private const string MaxStepsMessage = "I've reached the maximum number of steps. Please refine your request or approve pending actions.";
    private readonly AgentToolResultMapper _feedback;
    private readonly AgentConversation _conversation;
    private readonly AdviceService _advice;
    private readonly IServiceScopeFactory _scopes;
    private readonly ToolRegistry _registry;
    private readonly IReadOnlySet<string>? _enabledToolNames;
    private ClaudeAgentModelClient _model;
    private OrderedAgentRunner _runner;
    private readonly TranscriptMessage[] _initialTranscript;
    private readonly ClaudeClient _client;
    private string[] _toolOrder = [];
    private IReadOnlyList<IAgentTool> _tools = [];
    private readonly AdviceCheckpointMapper _mapper;
    private readonly SemaphoreSlim _gate = new(1, 1);
    private OrderedAgentRunResult? _result;
    private bool _started;
    private bool _faulted;
    private bool _lastTurnCancelled;
    private int _turnStartIndex;
    private string? _activeLatestEditorContent;
    private readonly List<AgentProcessEvent> _turnEvents = [];
    private readonly List<AgentCitation> _turnCitations = [];
    private readonly Dictionary<int, (List<AgentCitation> Citations, List<AgentProcessEvent> ProcessEvents)> _assistantMetadata = new();
    private readonly Dictionary<(int Batch, string CallId), ToolTrace> _observedTraces = new();
    private List<(int Batch, string CallId)> _runnerTraceKeys = [];
    private bool _traceCorrelationLost;

    public AgentSessionFacade(AgentConversation conversation, ClaudeClient client,
        IServiceScopeFactory scopes, ToolRegistry registry, AdviceService advice,
        IReadOnlySet<string>? enabledToolNames = null)
    {
        ArgumentNullException.ThrowIfNull(conversation);
        ArgumentNullException.ThrowIfNull(scopes);
        ArgumentNullException.ThrowIfNull(registry);
        ArgumentNullException.ThrowIfNull(advice);
        if (conversation.PendingAdviceIds.Count != 0 || advice.GetPendingForConversation(conversation.Id).Count != 0)
            throw new ArgumentException("A new session cannot import pending Advice.", nameof(conversation));
        _conversation = conversation;
        _advice = advice;
        _scopes = scopes;
        _registry = registry;
        _enabledToolNames = enabledToolNames != null
            ? new HashSet<string>(enabledToolNames, StringComparer.Ordinal)
            : null;
        _client = client;
        _feedback = new AgentToolResultMapper
        {
            IsReadOnlyBlockedWriteTool = name => !conversation.CanEditDocument && registry.IsWriteTool(name)
        };
        RefreshTools();
        var initial = AgentHistoryMapper.ImportCompletedLegacyHistoryLossy(conversation.Messages);
        _model = CreateModelClient(initial.InitialReasoning);
        _initialTranscript = initial.Transcript.Select(message => message.DeepCopy()).ToArray();
        _runner = new OrderedAgentRunner(_model);
        _turnStartIndex = initial.Transcript.Count;
        _mapper = new AdviceCheckpointMapper(conversation.Id, advice, registry, _feedback);
    }

    private ClaudeAgentModelClient CreateModelClient(IReadOnlyDictionary<int, string?> initialReasoning) =>
        new(_client, _toolOrder, initialReasoning: initialReasoning)
        {
            ToolResultText = _feedback.GetText,
            FinalSynthesisAtAttempt = MaxIterations,
            FinalSynthesisReminder = AgentService.FinalSynthesisReminder
        };

    private void RefreshTools()
    {
        AgentConversation conversation;
        lock (_decisions) conversation = _conversation;
        _toolOrder = _registry.AllTools
            .Where(tool => AgentService.IsToolAvailableForConversation(_registry, conversation, tool.ProtocolTool.Name) &&
                           (_enabledToolNames == null || _enabledToolNames.Contains(tool.ProtocolTool.Name)))
            .Select(tool => tool.ProtocolTool.Name)
            .ToArray();
        _tools = AgentSessionToolFactory.Create(
            _scopes,
            conversation,
            _registry,
            _feedback,
            () => _activeLatestEditorContent,
            RecordReadToolEvent,
            _enabledToolNames);
    }

    private void RecordReadToolEvent(AgentProcessEvent processEvent, List<AgentCitation> citations)
    {
        _turnEvents.Add(processEvent);
        foreach (var citation in citations)
        {
            if (_turnCitations.All(existing => existing.DocumentId != citation.DocumentId))
            {
                _turnCitations.Add(citation);
            }
        }
    }

    public async Task<OrderedAgentRunResult> StartAsync()
    {
        await _gate.WaitAsync();
        CancellationTokenSource? turnCts = null;
        try
        {
            if (_started) throw new InvalidOperationException("This session has already started.");
            _started = true;
            _lastTurnCancelled = false;
            _turnEvents.Clear();
            _turnCitations.Clear();
            turnCts = new CancellationTokenSource();
            lock (_decisions)
            {
                lock (_conversation.SyncRoot)
                {
                    _conversation.ActiveTurnCts = turnCts;
                    _conversation.ActiveProcessEvents.Clear();
                    _conversation.State = AgentState.Thinking;
                    _conversation.Version++;
                }
            }
            try
            {
                Synchronize(await _runner.RunAsync(new AgentRunRequest(_initialTranscript, _tools,
                    new AgentRunOptions(MaxIterations: 10)), cancellationToken: turnCts.Token));
                return Copy(_result!);
            }
            catch (OperationCanceledException) when (turnCts.IsCancellationRequested)
            {
                HandleTurnCancelled();
                throw;
            }
            catch
            {
                Fault();
                throw;
            }
        }
        finally
        {
            if (turnCts != null)
            {
                lock (_decisions)
                {
                    lock (_conversation.SyncRoot)
                    {
                        if (ReferenceEquals(_conversation.ActiveTurnCts, turnCts))
                        {
                            _conversation.ActiveTurnCts = null;
                        }
                    }
                }
                turnCts.Dispose();
            }
            _gate.Release();
        }
    }

    private readonly object _decisions = new();
    private readonly Dictionary<Guid, (string CallId, ApprovalDecision Decision, string? LatestDocumentContent)> _reserved = new();

    // The short projection/reservation lock never spans handler/model awaits. Sibling decisions
    // can bind against the immutable current checkpoint while serialized dispatch is in flight.
    // Never trust mutable Advice arguments.
    internal bool ReserveDecision(Guid adviceId, ApprovalDecision decision, string? latestDocumentContent = null)
    {
        lock (_decisions)
        {
            try
            {
                if (_faulted || _result == null || _reserved.ContainsKey(adviceId)) return false;
                var callId = _mapper.RequireCurrentPendingCall(adviceId, _result);
                _reserved.Add(adviceId, (callId, decision, latestDocumentContent));
                _advice.UpdateStatus(adviceId, decision == ApprovalDecision.Execute ? AdviceStatus.Approved : AdviceStatus.Rejected);
                lock (_conversation.SyncRoot)
                {
                    _conversation.PendingAdviceIds.RemoveAll(id => id == adviceId);
                    _conversation.State = AgentState.Thinking;
                    _conversation.LastActivity = DateTime.UtcNow;
                    _conversation.Version++;
                }
                return true;
            }
            catch (InvalidOperationException) { return false; }
        }
    }

    public Task<OrderedAgentRunResult> ResolveAsync(Guid adviceId, ApprovalDecision decision) =>
        ResolveCoreAsync(adviceId, decision, reserved: false, latestDocumentContent: null);

    public Task<OrderedAgentRunResult> ResolveAsync(Guid adviceId, ApprovalDecision decision, string? latestDocumentContent) =>
        ResolveCoreAsync(adviceId, decision, reserved: false, latestDocumentContent);

    internal Task<OrderedAgentRunResult> DispatchReservedAsync(Guid adviceId, ApprovalDecision decision) =>
        ResolveCoreAsync(adviceId, decision, reserved: true, latestDocumentContent: null);

    private async Task<OrderedAgentRunResult> ResolveCoreAsync(
        Guid adviceId,
        ApprovalDecision decision,
        bool reserved,
        string? latestDocumentContent)
    {
        await _gate.WaitAsync();
        try
        {
            if (_faulted) throw new InvalidOperationException("This session cannot resume after a dispatch or projection failure.");
            if (decision is not (ApprovalDecision.Execute or ApprovalDecision.Reject))
                throw new ArgumentOutOfRangeException(nameof(decision));
            var current = _result ?? throw new InvalidOperationException("This session has not started.");
            string callId;
            string? effectiveLatestContent = latestDocumentContent;
            lock (_decisions)
            {
                if (reserved)
                {
                    if (!_reserved.TryGetValue(adviceId, out var reservation) || reservation.Decision != decision)
                        throw new InvalidOperationException("Advice has no queued reservation.");
                    callId = reservation.CallId;
                    effectiveLatestContent = reservation.LatestDocumentContent;
                    _reserved.Remove(adviceId); // Consume before any side effect, including failures.
                }
                else callId = _mapper.RequireCurrentPendingCall(adviceId, current);
                // Validate association first, then change status before any handler executes. This
                // dispatch gate spans status, dispatch and both projections; this short monitor
                // is released before any handler/model await.
                _advice.UpdateStatus(adviceId, decision == ApprovalDecision.Execute ? AdviceStatus.Approved : AdviceStatus.Rejected);
                lock (_conversation.SyncRoot)
                {
                    _conversation.PendingAdviceIds.RemoveAll(id => id == adviceId);
                    _conversation.State = AgentState.Thinking;
                    _conversation.Version++;
                }
            }

            if (decision == ApprovalDecision.Execute)
            {
                var deniedMessage = await VerifyLiveEditPermissionAsync();
                if (deniedMessage != null)
                {
                    lock (_decisions)
                    {
                        _advice.SetResult(adviceId, null, deniedMessage);
                        lock (_conversation.SyncRoot)
                        {
                            _conversation.CanEditDocument = false;
                            _conversation.PendingAdviceIds.RemoveAll(id => id == adviceId);
                            _conversation.Messages.Add(new ToolMessagesItem
                            {
                                Role = "tool",
                                ToolCallId = callId,
                                Content = deniedMessage
                            });
                            var stillPending = _advice.GetPendingForConversation(_conversation.Id);
                            _conversation.State = stillPending.Count > 0
                                ? AgentState.AwaitingApproval
                                : AgentState.Completed;
                            _conversation.LastActivity = DateTime.UtcNow;
                            _conversation.Version++;
                        }
                    }
                    return Copy(_result!);
                }
            }

            try
            {
                var call = current.Checkpoint!.Resolutions.Single(item => item.Call.Id == callId).Call;
                _feedback.Begin(current.Transcript.Count - 1, callId, call.Name);
                _activeLatestEditorContent = effectiveLatestContent;
                // Resolve coalesces *all* earlier IDs, then orders current resolutions.
                // Preserve the already observed ledger; predict only the runner's retained
                // prefix, never correlate a new trace to an earlier call by bare ID.
                var resolutionIds = current.Checkpoint.Resolutions.Select(item => item.Call.Id).ToHashSet(StringComparer.Ordinal);
                var retained = _runnerTraceKeys.Where(key => !resolutionIds.Contains(key.CallId)).ToList();
                foreach (var resolution in current.Checkpoint.Resolutions)
                    if (_runnerTraceKeys.Any(key => key.CallId == resolution.Call.Id) ||
                        resolution.Call.Id == callId && decision == ApprovalDecision.Execute)
                        retained.Add(resolution.Call.Id == callId && decision == ApprovalDecision.Execute
                            ? (current.Transcript.Count - 1, callId)
                            : _runnerTraceKeys.Last(key => key.CallId == resolution.Call.Id));
                try { Synchronize(await _runner.ResolveAsync(current.Checkpoint, _tools, callId, decision), retained); }
                finally
                {
                    _activeLatestEditorContent = null;
                    _feedback.End();
                }
                return Copy(_result!);
            }
            catch
            {
                // A write may already have happened; no retry from the old checkpoint.
                Fault();
                throw;
            }
        }
        finally { _gate.Release(); }
    }

    private async Task<string?> VerifyLiveEditPermissionAsync()
    {
        bool canEdit;
        Guid documentId;
        string userId;
        lock (_decisions)
        {
            canEdit = _conversation.CanEditDocument;
            documentId = _conversation.DocumentId;
            userId = _conversation.UserId;
        }

        if (!canEdit)
        {
            return "Permission denied: this conversation is read-only.";
        }

        if (documentId == Guid.Empty)
        {
            return null;
        }

        using var authScope = _scopes.CreateScope();
        var accessService = authScope.ServiceProvider.GetService<DocumentAccessService>();
        if (accessService == null)
        {
            return null;
        }

        var canStillEdit = await accessService.CanEditAsync(userId, documentId);
        return canStillEdit
            ? null
            : "Permission denied: you no longer have edit access to this document.";
    }

    // A trusted caller may supply the latest editor snapshot, but validation must precede
    // every mutation. Never rebuild continuation history from the mutable UI projection.
    public async Task<OrderedAgentRunResult> ContinueAsync(string userId, string userMessage,
        string? documentContent = null)
    {
        await _gate.WaitAsync();
        CancellationTokenSource? turnCts = null;
        try
        {
            if (_faulted) throw new InvalidOperationException("This session cannot continue after a dispatch or projection failure.");
            if (!_started) throw new InvalidOperationException("This session has not started.");
            var current = _result;
            if (current == null && !_lastTurnCancelled)
                throw new InvalidOperationException("This session has not started.");
            string content;
            Guid documentId;
            string? documentTitle;
            bool canEdit;
            lock (_decisions)
            {
                var outcomeAllowsContinue = current == null
                    ? _lastTurnCancelled
                    : current.Checkpoint == null &&
                      (_lastTurnCancelled || current.Outcome is OrderedAgentRunOutcome.Completed
                          or OrderedAgentRunOutcome.MaxIterations
                          or OrderedAgentRunOutcome.ModelFailure
                          or OrderedAgentRunOutcome.Cancelled);
                if (userId != _conversation.UserId || string.IsNullOrWhiteSpace(userMessage) ||
                    _reserved.Count != 0 || !outcomeAllowsContinue)
                    throw new InvalidOperationException("This session cannot continue with this request.");
                canEdit = _conversation.CanEditDocument;
                documentId = _conversation.DocumentId;
                documentTitle = _conversation.DocumentTitle;
                content = canEdit && !string.IsNullOrWhiteSpace(documentContent)
                    ? documentContent
                    : _conversation.DocumentContent;
            }

            var baseTranscript = current?.Transcript ?? _initialTranscript;
            var transcript = baseTranscript.Select(message => message.DeepCopy()).ToList();
            // Preserve the legacy budget notice on the next turn without importing mutable UI.
            // This is host-authored context, not an additional model call/completion.
            if (current?.Outcome == OrderedAgentRunOutcome.MaxIterations)
                transcript.Add(TranscriptMessage.Assistant([new TextBlock(MaxStepsMessage)]));

            var hasDocument = documentId != Guid.Empty || !string.IsNullOrEmpty(content);
            var reminder = !hasDocument
                ? AgentService.WorkspaceOnlySystemReminder
                : canEdit
                    ? AgentService.DocumentSystemReminder
                    : AgentService.ReadOnlyDocumentSystemReminder;
            transcript.Add(new TranscriptMessage(TranscriptRole.User, [new TextBlock(reminder)], IsMeta: true));
            if (hasDocument)
            {
                transcript.Add(new TranscriptMessage(TranscriptRole.User,
                    [new TextBlock(AgentService.BuildDocumentContextBlock(
                        documentTitle,
                        documentId,
                        content,
                        canEdit,
                        isUpdate: true))], IsMeta: true));
            }
            transcript.Add(TranscriptMessage.User(userMessage));

            var reasoning = _model.GetReasoningSnapshot()
                .Where(pair => pair.Key >= 0 && pair.Key < baseTranscript.Count &&
                    baseTranscript[pair.Key].Role == TranscriptRole.Assistant)
                .ToDictionary(pair => pair.Key, pair => pair.Value);
            RefreshTools();
            _model = CreateModelClient(reasoning);
            _runner = new OrderedAgentRunner(_model);
            _turnStartIndex = transcript.Count;
            _lastTurnCancelled = false;
            _turnEvents.Clear();
            _turnCitations.Clear();
            _observedTraces.Clear();
            _runnerTraceKeys.Clear();
            _traceCorrelationLost = false;
            turnCts = new CancellationTokenSource();
            lock (_decisions)
            {
                lock (_conversation.SyncRoot)
                {
                    _conversation.DocumentContent = content;
                    if (hasDocument)
                    {
                        _conversation.LastInjectedDocumentHash = AgentService.ComputeContentHash(content);
                    }
                    _conversation.ActiveTurnCts = turnCts;
                    _conversation.ActiveProcessEvents.Clear();
                    _conversation.ErrorMessage = null;
                    _conversation.State = AgentState.Thinking;
                    _conversation.LastActivity = DateTime.UtcNow;
                    _conversation.LoopCount = 0;
                    _conversation.Version++;
                }
            }
            try
            {
                Synchronize(await _runner.RunAsync(new AgentRunRequest(transcript, _tools,
                    new AgentRunOptions(MaxIterations: 10)), cancellationToken: turnCts.Token));
                return Copy(_result!);
            }
            catch (OperationCanceledException) when (turnCts.IsCancellationRequested)
            {
                HandleTurnCancelled();
                throw;
            }
            catch
            {
                Fault();
                throw;
            }
        }
        finally
        {
            if (turnCts != null)
            {
                lock (_decisions)
                {
                    lock (_conversation.SyncRoot)
                    {
                        if (ReferenceEquals(_conversation.ActiveTurnCts, turnCts))
                        {
                            _conversation.ActiveTurnCts = null;
                        }
                    }
                }
                turnCts.Dispose();
            }
            _gate.Release();
        }
    }

    public async Task<OrderedAgentRunResult?> GetSnapshotAsync()
    {
        await _gate.WaitAsync();
        try { return _result == null ? null : Copy(_result); }
        finally { _gate.Release(); }
    }

    // Capture an independent runtime snapshot under the same
    // gate as canonical history and document updates. The trusted boundary excludes imported
    // history and earlier turns; evaluation belongs to a separate consumer assembly.
    public async Task<AgentSessionRuntimeSnapshot> GetRuntimeSnapshotAsync()
    {
        await _gate.WaitAsync();
        try
        {
            if (_faulted) throw new InvalidOperationException("Faulted session snapshot is unavailable.");
            lock (_decisions)
                return new AgentSessionRuntimeSnapshot(
                    Copy(_result ?? throw new InvalidOperationException("This session has not started.")),
                    _turnStartIndex, _conversation.DocumentContent, Array.AsReadOnly(_toolOrder.ToArray()))
                {
                    ObservedTraces = new Dictionary<(int Batch, string CallId), ToolTrace>(
                        _traceCorrelationLost ? new Dictionary<(int Batch, string CallId), ToolTrace>() : _observedTraces)
                };
        }
        finally { _gate.Release(); }
    }

    private void Synchronize(OrderedAgentRunResult result, List<(int Batch, string CallId)>? retained = null)
    {
        lock (_decisions) SynchronizeCore(result, retained);
    }

    private void SynchronizeCore(OrderedAgentRunResult result, List<(int Batch, string CallId)>? retained)
    {
        CaptureTraces(result, retained ?? []);
        _result = Copy(result); // Canonical evidence survives independently of the lossy UI.
        // A completion rejected by runner validation may have adapter reasoning but no
        // appended assistant. Pending reasoning is not canonical evidence and cannot project.
        var reasoning = _model.GetReasoningSnapshot()
            .Where(pair => pair.Key >= 0 && pair.Key < result.Transcript.Count &&
                result.Transcript[pair.Key].Role == TranscriptRole.Assistant)
            .ToDictionary(pair => pair.Key, pair => pair.Value);

        if (result.Outcome == OrderedAgentRunOutcome.Completed && result.Transcript.Count > 0)
        {
            var lastIndex = result.Transcript.Count - 1;
            var lastMessage = result.Transcript[lastIndex];
            if (lastMessage.Role == TranscriptRole.Assistant && lastMessage.ToolCalls.Count == 0)
            {
                var finalText = string.Concat(lastMessage.Content.OfType<TextBlock>().Select(block => block.Text));
                if (!string.IsNullOrWhiteSpace(finalText) && (_turnCitations.Count > 0 || _turnEvents.Count > 0 || _conversation.Citations.Count > 0))
                {
                    List<AgentCitation> allCitations;
                    lock (_conversation.SyncRoot) allCitations = [.. _conversation.Citations];
                    var messageCitations = AgentService.CollectMessageCitations(finalText, _turnCitations, allCitations);
                    _assistantMetadata[lastIndex] = (messageCitations, [.. _turnEvents]);
                }
            }
        }

        var messages = AgentHistoryMapper.ProjectForUi(result, reasoning, _feedback.GetText, _assistantMetadata);
        _mapper.Synchronize(_conversation, result);
        if (result.Outcome == OrderedAgentRunOutcome.MaxIterations ||
            result.Outcome == OrderedAgentRunOutcome.Completed &&
            result.Iterations >= MaxIterations &&
            string.IsNullOrWhiteSpace(result.FinalText))
            messages.Add(new ToolMessagesItem
            {
                Role = "assistant",
                Content = MaxStepsMessage,
                Citations = _turnCitations.Count > 0 ? [.. _turnCitations] : null,
                ProcessEvents = _turnEvents.Count > 0 ? [.. _turnEvents] : null
            });

        lock (_conversation.SyncRoot)
        {
            _conversation.Messages = messages;
            _conversation.ActiveProcessEvents.Clear();
            _conversation.LoopCount = result.Iterations;
            _conversation.LastActivity = DateTime.UtcNow;
            _conversation.ErrorMessage = result.Outcome == OrderedAgentRunOutcome.ModelFailure ? "Model execution failed." : null;
            _conversation.State = result.Outcome switch
            {
                OrderedAgentRunOutcome.AwaitingApproval => _reserved.Count == 0 ? AgentState.AwaitingApproval : AgentState.Thinking,
                OrderedAgentRunOutcome.Completed or OrderedAgentRunOutcome.MaxIterations => AgentState.Completed,
                OrderedAgentRunOutcome.Cancelled => AgentState.Cancelled,
                _ => AgentState.Error // Unsupported terminal outcomes are not silently presented as success.
            };
            _conversation.Version++;
        }
    }

    private void CaptureTraces(OrderedAgentRunResult result, List<(int Batch, string CallId)> retained)
    {
        if (_traceCorrelationLost) return;
        var dispatched = new Dictionary<(int Batch, string CallId), ToolResult>();
        for (var batch = _turnStartIndex; batch < result.Transcript.Count; batch++)
        {
            var message = result.Transcript[batch];
            if (message.Role != TranscriptRole.Assistant) continue;
            foreach (var call in message.ToolCalls)
            {
                var output = batch + 1 < result.Transcript.Count
                    ? result.Transcript[batch + 1].ToolResults.SingleOrDefault(item => item.CallId == call.Id)
                    : result.Checkpoint?.Resolutions.SingleOrDefault(item => item.Call.Id == call.Id)?.Result;
                if (output?.Outcome is ToolOutcome.Succeeded or ToolOutcome.Failed)
                    dispatched.Add((batch, call.Id), output);
            }
        }
        var keys = retained.Concat(dispatched.Keys.Where(key => !_observedTraces.ContainsKey(key) && !retained.Contains(key))).ToList();
        var traces = result.Checkpoint?.CompletedTraces ?? result.Traces;
        if (keys.Count != traces.Count)
        {
            _traceCorrelationLost = true;
            return;
        }
        for (var i = 0; i < keys.Count; i++)
        {
            var trace = traces[i];
            var key = keys[i];
            if (!dispatched.TryGetValue(key, out var output) || trace.CallId != key.CallId ||
                trace.ToolName != output.Name || trace.Outcome != output.Outcome ||
                _observedTraces.TryGetValue(key, out var observed) && observed != trace)
            {
                _traceCorrelationLost = true;
                return;
            }
        }
        for (var i = 0; i < keys.Count; i++) _observedTraces[keys[i]] = traces[i];
        _runnerTraceKeys = keys;
    }

    private void HandleTurnCancelled()
    {
        lock (_decisions)
        {
            _lastTurnCancelled = true;
            lock (_conversation.SyncRoot)
            {
                _conversation.ActiveProcessEvents.Clear();
                if (_conversation.State == AgentState.Thinking)
                {
                    _conversation.State = AgentState.Cancelled;
                }
                _conversation.LastActivity = DateTime.UtcNow;
                _conversation.Version++;
            }
        }
    }

    private void Fault()
    {
        lock (_decisions) FaultCore();
    }

    private void FaultCore()
    {
        _faulted = true;
        lock (_conversation.SyncRoot)
        {
            _conversation.ActiveProcessEvents.Clear();
            _conversation.State = AgentState.Error;
            _conversation.ErrorMessage = "Session execution failed.";
            _conversation.LastActivity = DateTime.UtcNow;
            _conversation.Version++;
        }
    }

    private static OrderedAgentRunResult Copy(OrderedAgentRunResult result) => result with
    {
        Checkpoint = result.Checkpoint?.DeepCopy(),
        Results = result.Results.Select(item => item.DeepCopy()).ToArray(),
        Traces = result.Traces.ToArray(),
        Transcript = result.Transcript.Select(message => message.DeepCopy()).ToArray()
    };
}
