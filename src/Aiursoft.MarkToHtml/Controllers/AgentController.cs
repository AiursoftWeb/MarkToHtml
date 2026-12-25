using System.Globalization;
using Aiursoft.MarkToHtml.Entities;
using Aiursoft.MarkToHtml.Models.AgentViewModels;
using Aiursoft.MarkToHtml.Services;
using Aiursoft.MarkToHtml.Services.Agent;
using Aiursoft.WebTools.Attributes;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Mvc;
using Newtonsoft.Json;

namespace Aiursoft.MarkToHtml.Controllers;

[Authorize]
public class AgentController(
    IAgentService agentService,
    AdviceService adviceService,
    DocumentAccessService accessService,
    UserManager<User> userManager,
    AgentRequestLimiter rateLimiter) : Controller
{
    public static bool IsAgentConfigured(string? endpoint, string? model) =>
        !string.IsNullOrWhiteSpace(endpoint) && !string.IsNullOrWhiteSpace(model);

    private ObjectResult ForbiddenJson() =>
        StatusCode(StatusCodes.Status403Forbidden, new { Error = "Access denied." });

    private ObjectResult RateLimitedJson(TimeSpan? retryAfter)
    {
        var effectiveRetry = retryAfter ?? TimeSpan.FromMinutes(1);
        var retryAfterSeconds = Math.Max(1, (int)Math.Ceiling(effectiveRetry.TotalSeconds));
        var retryMinutes = Math.Max(1, (int)Math.Ceiling(effectiveRetry.TotalMinutes));
        Response.Headers.RetryAfter = retryAfterSeconds.ToString(CultureInfo.InvariantCulture);
        return StatusCode(StatusCodes.Status429TooManyRequests, new
        {
            Error = $"You can ask up to {AgentRequestLimiter.AuthenticatedRateLimit} questions every 15 minutes. Try again in {retryMinutes} min.",
            Code = "RateLimited",
            RetryAfterSeconds = retryAfterSeconds
        });
    }

    [HttpPost]
    [LimitPerMin(60)]
    [ValidateAntiForgeryToken]
    public async Task<IActionResult> SendMessage([FromBody] SendMessageRequest request)
    {
        if (string.IsNullOrWhiteSpace(request.Message))
            return BadRequest(new { Error = "Message is required." });

        var userId = userManager.GetUserId(User)!;

        // Continue existing conversation
        if (request.ConversationId.HasValue)
        {
            var conversation = agentService.GetConversation(request.ConversationId.Value);
            if (conversation == null || conversation.UserId != userId ||
                conversation.State is AgentState.Thinking or AgentState.AwaitingApproval)
                return BadRequest(new { Error = "Conversation not found, not yours, or still processing." });

            var continueLimit = rateLimiter.TryAcquire(userId);
            if (!continueLimit.Allowed)
                return RateLimitedJson(continueLimit.RetryAfter);

            // Only accept editor content after checking conversation access, editability, and state.
            if (conversation.CanEditDocument && !string.IsNullOrWhiteSpace(request.FullDocumentContent))
            {
                conversation.DocumentContent = request.FullDocumentContent;
            }

            var conversationId = agentService.ContinueRun(
                request.ConversationId.Value, userId, request.Message);
            if (conversationId == null)
                return BadRequest(new { Error = "Conversation not found, not yours, or still processing." });
            return Ok(new { ConversationId = conversationId.Value, conversation.CanEditDocument });
        }

        // Start new conversation in workspace Q&A (read-only) mode when no document is open
        if (request.DocumentId == Guid.Empty)
        {
            var workspaceLimit = rateLimiter.TryAcquire(userId);
            if (!workspaceLimit.Allowed)
                return RateLimitedJson(workspaceLimit.RetryAfter);

            var workspaceConversationId = await agentService.StartRun(
                userId: userId,
                documentId: Guid.Empty,
                documentContent: string.Empty,
                documentTitle: null,
                userMessage: request.Message,
                canEditDocument: false,
                isPublicContextDocument: false);
            return Ok(new { ConversationId = workspaceConversationId, CanEditDocument = false });
        }

        // Verify document access (owner, shared editable, shared read-only, or currently viewed public doc)
        var access = await accessService.GetAccessLevelAsync(userId, request.DocumentId, allowPublicRead: true);
        if (!access.DocumentExists)
            return NotFound(new { Error = "Document not found." });

        if (access.Level == DocumentAccessLevel.None || access.Document == null)
            return ForbiddenJson();

        var docLimit = rateLimiter.TryAcquire(userId);
        if (!docLimit.Allowed)
            return RateLimitedJson(docLimit.RetryAfter);

        var canEdit = access.Level is DocumentAccessLevel.Owner or DocumentAccessLevel.Editable;
        // Only trust client-supplied editor content when the user actually has edit permission.
        var documentContent = canEdit && request.FullDocumentContent != null
            ? request.FullDocumentContent
            : access.Document.Content ?? string.Empty;

        var newConversationId = await agentService.StartRun(
            userId: userId,
            documentId: request.DocumentId,
            documentContent: documentContent,
            documentTitle: access.Document.Title,
            userMessage: request.Message,
            canEditDocument: canEdit,
            isPublicContextDocument: access.IsPublicOnly);
        return Ok(new { ConversationId = newConversationId, CanEditDocument = canEdit });
    }

    [HttpGet]
    [LimitPerMin(240)]
    public IActionResult Status(Guid conversationId)
    {
        var conversation = agentService.GetConversation(conversationId);
        if (conversation == null)
            return NotFound(new { Error = "Conversation not found." });

        var userId = userManager.GetUserId(User)!;
        if (conversation.UserId != userId)
            return ForbiddenJson();

        return Ok(BuildStatusViewModel(conversation));
    }

    [HttpGet]
    [LimitPerMin(120)]
    [ResponseCache(NoStore = true, Location = ResponseCacheLocation.None)]
    public async Task Stream(Guid conversationId, CancellationToken cancellationToken)
    {
        var conversation = agentService.GetConversation(conversationId);
        if (conversation == null)
        {
            Response.StatusCode = StatusCodes.Status404NotFound;
            return;
        }

        var userId = userManager.GetUserId(User)!;
        if (conversation.UserId != userId)
        {
            Response.StatusCode = StatusCodes.Status403Forbidden;
            return;
        }

        var subscription = conversation.Subscribe();
        using var lease = subscription.Lease;
        Response.Headers.ContentType = "text/event-stream; charset=utf-8";
        Response.Headers.CacheControl = "no-cache, no-transform";
        Response.Headers["X-Accel-Buffering"] = "no";

        var initial = BuildStatusViewModel(conversation);
        var lastSentVersion = initial.Version;
        await WriteSseEventAsync("snapshot", initial, cancellationToken);
        if (initial.State != nameof(AgentState.Thinking))
        {
            return;
        }

        try
        {
            while (!cancellationToken.IsCancellationRequested)
            {
                using var keepaliveCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
                keepaliveCts.CancelAfter(TimeSpan.FromSeconds(15));
                bool hasNext;
                try
                {
                    hasNext = await subscription.Reader.WaitToReadAsync(keepaliveCts.Token);
                }
                catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
                {
                    await Response.WriteAsync(": keepalive\n\n", cancellationToken);
                    await Response.Body.FlushAsync(cancellationToken);
                    continue;
                }

                if (!hasNext)
                {
                    var finalVm = BuildStatusViewModel(conversation);
                    if (finalVm.Version != lastSentVersion)
                    {
                        await WriteSseEventAsync("snapshot", finalVm, cancellationToken);
                    }
                    break;
                }

                while (subscription.Reader.TryRead(out var ev))
                {
                    if (ev.Kind == "delta")
                    {
                        await WriteSseEventAsync("delta", new { ev.Text, ev.Reset }, cancellationToken);
                    }
                    else
                    {
                        var vm = BuildStatusViewModel(conversation);
                        if (vm.Version != lastSentVersion)
                        {
                            lastSentVersion = vm.Version;
                            await WriteSseEventAsync("snapshot", vm, cancellationToken);
                        }

                        if (vm.State != nameof(AgentState.Thinking))
                        {
                            return;
                        }
                    }
                }
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            // Client disconnected.
        }
    }

    private async Task WriteSseEventAsync(string eventName, object payload, CancellationToken cancellationToken)
    {
        var json = JsonConvert.SerializeObject(payload);
        await Response.WriteAsync($"event: {eventName}\ndata: {json}\n\n", cancellationToken);
        await Response.Body.FlushAsync(cancellationToken);
    }

    private AgentStatusViewModel BuildStatusViewModel(AgentConversation conversation)
    {
        var conversationId = conversation.Id;
        List<ChatMessageViewModel> messages;
        List<AgentProcessEventViewModel> activeEvents;
        List<AgentCitationViewModel> allCitations;
        string state;
        int version;
        string? errorMessage;
        string? streamingText;
        string? updatedContent = null;

        lock (conversation.SyncRoot)
        {
            messages = conversation.Messages
                .Where(m => m.Role != "system" && !m.IsMeta)
                .Select(m => new ChatMessageViewModel
                {
                    Role = m.Role ?? "unknown",
                    Content = m.Content,
                    ToolCalls = m.ToolCalls?.Select(tc => new ToolCallViewModel
                    {
                        Id = tc.Id,
                        Name = tc.Function?.Name,
                        Arguments = tc.Function?.Arguments
                    }).ToList(),
                    ToolCallId = m.ToolCallId,
                    IsMeta = m.IsMeta,
                    Citations = m.Citations?.Select(MapCitation).ToList() ?? [],
                    ProcessEvents = m.ProcessEvents?.Select(MapProcessEvent).ToList() ?? []
                }).ToList();

            activeEvents = conversation.ActiveProcessEvents.Select(MapProcessEvent).ToList();
            allCitations = conversation.Citations.Select(MapCitation).ToList();
            state = conversation.State.ToString();
            version = conversation.Version;
            errorMessage = conversation.ErrorMessage;
            streamingText = conversation.StreamingText.Length > 0 ? conversation.StreamingText.ToString() : null;

            if (conversation.DocumentContentUpdated)
            {
                updatedContent = agentService.GetUpdatedDocumentContent(conversationId);
                conversation.DocumentContentUpdated = false;
            }
        }

        var pendingAdvice = adviceService.GetPendingForConversation(conversationId);
        foreach (var msg in messages.Where(m => m.ToolCalls?.Count > 0))
        {
            if (msg.ToolCalls == null) continue;
            foreach (var tc in msg.ToolCalls)
            {
                var matchingAdvice = pendingAdvice.FirstOrDefault(a => a.ToolCallId == tc.Id);
                if (matchingAdvice != null)
                {
                    msg.AdviceId = matchingAdvice.Id;
                    msg.AdviceStatus = matchingAdvice.Status.ToString();
                }
            }
        }

        var adviceViewModels = pendingAdvice.Select(a => new AdviceViewModel
        {
            AdviceId = a.Id,
            ToolDisplayName = a.ToolDisplayName,
            ParameterDisplay = a.ParameterDisplay,
            Status = a.Status.ToString(),
            DiffHunks = a.DiffHunks?.Select(h => new DiffHunkViewModel
            {
                OldStart = h.OldStart,
                OldLines = h.OldLines,
                NewStart = h.NewStart,
                NewLines = h.NewLines,
                Lines = h.Lines
            }).ToList(),
            OldString = a.Parameters.TryGetValue("oldString", out var oldStr) ? oldStr?.ToString() : null,
            NewString = a.Parameters.TryGetValue("newString", out var newStr) ? newStr?.ToString() : null,
            Parameters = a.DisplayParameters.Select(p => new ParameterItemViewModel
            {
                Key = p.Key,
                DisplayKey = p.DisplayKey,
                Value = p.Value
            }).ToList()
        }).ToList();

        return new AgentStatusViewModel
        {
            ConversationId = conversation.Id,
            DocumentId = conversation.DocumentId,
            DocumentTitle = conversation.DocumentTitle,
            CanEditDocument = conversation.CanEditDocument,
            State = state,
            Version = version,
            Messages = messages,
            PendingAdvice = adviceViewModels,
            ActiveProcessEvents = activeEvents,
            Citations = allCitations,
            UpdatedDocumentContent = updatedContent,
            ErrorMessage = errorMessage,
            StreamingText = streamingText
        };
    }

    [HttpGet]
    [LimitPerMin(120)]
    public IActionResult Conversations()
    {
        var userId = userManager.GetUserId(User)!;
        var items = agentService.ListConversations(userId)
            .Select(c => new AgentConversationSummaryViewModel
            {
                ConversationId = c.ConversationId,
                Title = c.Title,
                DocumentId = c.DocumentId,
                DocumentTitle = c.DocumentTitle,
                CanEditDocument = c.CanEditDocument,
                State = c.State,
                TurnCount = c.TurnCount,
                CreatedAt = c.CreatedAt,
                LastActivity = c.LastActivity
            }).ToList();
        return Ok(items);
    }

    [HttpPost]
    [LimitPerMin(60)]
    [ValidateAntiForgeryToken]
    public async Task<IActionResult> ApproveAdvice(Guid conversationId, Guid adviceId)
    {
        string? latestContent = null;
        if (Request.HasJsonContentType())
        {
            using var reader = new StreamReader(Request.Body);
            var rawBody = await reader.ReadToEndAsync();
            if (!string.IsNullOrWhiteSpace(rawBody))
            {
                try
                {
                    var body = JsonConvert.DeserializeObject<AdviceDecisionRequest>(rawBody);
                    if (body != null)
                    {
                        if (conversationId == Guid.Empty && body.ConversationId.HasValue)
                            conversationId = body.ConversationId.Value;
                        if (adviceId == Guid.Empty && body.AdviceId.HasValue)
                            adviceId = body.AdviceId.Value;
                        latestContent = body.FullDocumentContent;
                    }
                }
                catch (JsonException)
                {
                    return BadRequest(new { Error = "Invalid JSON payload." });
                }
            }
        }

        var conversation = agentService.GetConversation(conversationId);
        if (conversation == null) return NotFound();

        var userId = userManager.GetUserId(User)!;
        if (conversation.UserId != userId) return ForbiddenJson();

        if (!conversation.CanEditDocument)
            return ForbiddenJson();

        // Re-verify live edit permission before even queuing advice execution
        if (conversation.DocumentId != Guid.Empty)
        {
            var canStillEdit = await accessService.CanEditAsync(userId, conversation.DocumentId);
            if (!canStillEdit)
                return ForbiddenJson();
        }

        agentService.ApproveAdvice(conversationId, adviceId, latestContent);
        return Ok(new { success = true });
    }

    [HttpPost]
    [LimitPerMin(60)]
    [ValidateAntiForgeryToken]
    public IActionResult RejectAdvice(Guid conversationId, Guid adviceId)
    {
        var conversation = agentService.GetConversation(conversationId);
        if (conversation == null) return NotFound();

        var userId = userManager.GetUserId(User)!;
        if (conversation.UserId != userId) return ForbiddenJson();

        agentService.RejectAdvice(conversationId, adviceId);
        return Ok(new { success = true });
    }

    [HttpPost]
    [LimitPerMin(60)]
    [ValidateAntiForgeryToken]
    public IActionResult Stop(Guid conversationId)
    {
        var conversation = agentService.GetConversation(conversationId);
        if (conversation == null) return NotFound();

        var userId = userManager.GetUserId(User)!;
        if (conversation.UserId != userId) return ForbiddenJson();

        agentService.StopTurn(conversationId, userId);
        return Ok(new { success = true });
    }

    [HttpPost]
    [LimitPerMin(60)]
    [ValidateAntiForgeryToken]
    public IActionResult Delete(Guid conversationId)
    {
        var conversation = agentService.GetConversation(conversationId);
        if (conversation == null) return NotFound();

        var userId = userManager.GetUserId(User)!;
        if (conversation.UserId != userId) return ForbiddenJson();

        agentService.DeleteConversation(conversationId, userId);
        return Ok(new { success = true });
    }

    [HttpPost]
    [LimitPerMin(60)]
    [ValidateAntiForgeryToken]
    public IActionResult Cancel(Guid conversationId)
    {
        var conversation = agentService.GetConversation(conversationId);
        if (conversation == null) return NotFound();

        var userId = userManager.GetUserId(User)!;
        if (conversation.UserId != userId) return ForbiddenJson();

        agentService.CancelRun(conversationId);
        return Ok(new { success = true });
    }

    private static AgentCitationViewModel MapCitation(AgentCitation c) => new()
    {
        Label = c.Label,
        DocumentId = c.DocumentId,
        Title = c.Title,
        Url = c.Url,
        AccessLabel = c.AccessLabel
    };

    private static AgentProcessEventViewModel MapProcessEvent(AgentProcessEvent e) => new()
    {
        ToolName = e.ToolName,
        Label = e.Label,
        Query = e.Query,
        Status = e.Status,
        ResultCount = e.ResultCount,
        Citations = e.Citations.Select(MapCitation).ToList()
    };
}
