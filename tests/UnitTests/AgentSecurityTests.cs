using System.Collections.Concurrent;
using System.Net;
using System.Reflection;
using Aiursoft.MarkToHtml.Services;
using System.Security.Claims;
using System.Text.Json;
using Aiursoft.MarkToHtml.Controllers;
using Aiursoft.MarkToHtml.Entities;
using Aiursoft.MarkToHtml.Models.AgentViewModels;
using Aiursoft.MarkToHtml.Services.Agent;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace Aiursoft.MarkToHtml.Tests.UnitTests;

[TestClass]
public class AgentSecurityTests
{
    [TestMethod]
    public async Task SendMessage_OtherUsersConversation_DoesNotMutateContentOrContinue()
    {
        var conversation = CreateConversation("owner", AgentState.Completed);
        await AssertContinuationRejected(conversation, "other-user");
    }

    [TestMethod]
    [DataRow(AgentState.Thinking)]
    [DataRow(AgentState.AwaitingApproval)]
    public async Task SendMessage_BusyConversation_DoesNotMutateContentOrContinue(AgentState state)
    {
        var conversation = CreateConversation("owner", state);
        await AssertContinuationRejected(conversation, "owner");
    }

    [TestMethod]
    public async Task SendMessage_MissingConversation_DoesNotContinue()
    {
        var agent = new FakeAgentService(null);
        using var users = CreateUserManager();
        var controller = CreateController(agent, users, "owner");

        var result = await controller.SendMessage(new SendMessageRequest
        {
            ConversationId = Guid.NewGuid(),
            Message = "Continue editing",
            FullDocumentContent = "Untrusted editor content"
        });

        Assert.IsInstanceOfType<BadRequestObjectResult>(result);
        Assert.AreEqual(0, agent.ContinueCalls);
    }

    [TestMethod]
    [DataRow(AgentState.Completed, "Updated editor content")]
    [DataRow(AgentState.Error, "Updated editor content")]
    [DataRow(AgentState.Completed, null)]
    [DataRow(AgentState.Completed, "   ")]
    public async Task SendMessage_OwnIdleConversation_PreservesContinuationBehavior(
        AgentState state, string? editorContent)
    {
        var conversation = CreateConversation("owner", state);
        var originalContent = conversation.DocumentContent;
        var agent = new FakeAgentService(conversation);
        using var users = CreateUserManager();
        var controller = CreateController(agent, users, "owner");

        var result = await controller.SendMessage(new SendMessageRequest
        {
            ConversationId = conversation.Id,
            Message = "Continue editing",
            FullDocumentContent = editorContent
        });

        Assert.IsInstanceOfType<OkObjectResult>(result);
        var response = JsonSerializer.SerializeToElement(((OkObjectResult)result).Value);
        Assert.AreEqual(conversation.Id, response.GetProperty("ConversationId").GetGuid());
        Assert.AreEqual(1, agent.ContinueCalls);
        Assert.AreEqual(conversation.Id, agent.ContinuedId);
        Assert.AreEqual("owner", agent.ContinuedUserId);
        Assert.AreEqual("Continue editing", agent.ContinuedMessage);
        var expectedContent = string.IsNullOrWhiteSpace(editorContent) ? originalContent : editorContent;
        Assert.AreEqual(expectedContent, conversation.DocumentContent);
        Assert.AreEqual(expectedContent, agent.ContentWhenContinued,
            "The editor snapshot must be updated before ContinueRun is called.");
    }

    [TestMethod]
    public async Task SendMessage_ReadOnlyConversation_IgnoresClientSuppliedContent()
    {
        var conversation = CreateConversation("owner", AgentState.Completed);
        conversation.CanEditDocument = false;
        var originalContent = conversation.DocumentContent;
        var agent = new FakeAgentService(conversation);
        using var users = CreateUserManager();
        var controller = CreateController(agent, users, "owner");

        var result = await controller.SendMessage(new SendMessageRequest
        {
            ConversationId = conversation.Id,
            Message = "Follow-up question",
            FullDocumentContent = "Spoofed content"
        });

        Assert.IsInstanceOfType<OkObjectResult>(result);
        Assert.AreEqual(originalContent, conversation.DocumentContent);
    }

    [TestMethod]
    [DataRow(true)]
    [DataRow(false)]
    public void Advice_OtherConversation_DoesNotMutateAdviceOrEitherConversation(bool approve)
    {
        var ownerConversation = CreateConversation("owner", AgentState.AwaitingApproval);
        var otherConversation = CreateConversation("other-user", AgentState.AwaitingApproval);
        var adviceService = new AdviceService();
        var advice = CreateAdvice(adviceService, ownerConversation);
        CreateAdvice(adviceService, otherConversation);
        var service = CreateAgentService(adviceService, ownerConversation, otherConversation);
        var adviceBefore = JsonSerializer.Serialize(advice);
        var ownerBefore = JsonSerializer.Serialize(ownerConversation);
        var otherBefore = JsonSerializer.Serialize(otherConversation);

        DecideAdvice(service, otherConversation.Id, advice.Id, approve);

        Assert.AreEqual(adviceBefore, JsonSerializer.Serialize(advice));
        Assert.AreEqual(ownerBefore, JsonSerializer.Serialize(ownerConversation));
        Assert.AreEqual(otherBefore, JsonSerializer.Serialize(otherConversation));
        Assert.AreSame(advice, adviceService.Get(advice.Id));
    }

    [TestMethod]
    [DataRow(true)]
    [DataRow(false)]
    public void Advice_MissingConversation_DoesNotMutateAdvice(bool approve)
    {
        var removedConversation = CreateConversation("owner", AgentState.AwaitingApproval);
        var adviceService = new AdviceService();
        var advice = CreateAdvice(adviceService, removedConversation);
        // Deliberately retain the advice but do not register its conversation.
        var service = CreateAgentService(adviceService);
        var before = JsonSerializer.Serialize(advice);

        DecideAdvice(service, removedConversation.Id, advice.Id, approve);

        Assert.AreEqual(before, JsonSerializer.Serialize(advice));
        Assert.AreSame(advice, adviceService.Get(advice.Id));
        Assert.IsNull(service.GetConversation(removedConversation.Id));
    }

    [TestMethod]
    public async Task ExecuteAdviceAndResume_OtherConversation_DoesNotExecuteApprovedAdvice()
    {
        var ownerConversation = CreateConversation("owner", AgentState.AwaitingApproval);
        var otherConversation = CreateConversation("other-user", AgentState.AwaitingApproval);
        var adviceService = new AdviceService();
        var advice = CreateAdvice(adviceService, ownerConversation);
        adviceService.UpdateStatus(advice.Id, AdviceStatus.Approved);
        var service = CreateAgentService(adviceService, ownerConversation, otherConversation);
        var adviceBefore = JsonSerializer.Serialize(advice);
        var ownerBefore = JsonSerializer.Serialize(ownerConversation);
        var otherBefore = JsonSerializer.Serialize(otherConversation);
        var execute = typeof(AgentService).GetMethod("ExecuteAdviceAndResume",
            BindingFlags.Instance | BindingFlags.NonPublic);
        Assert.IsNotNull(execute);

        // Invoke the queued callback directly: no task runner, tools or model are started.
        await (Task)execute.Invoke(service, new object?[] { null, otherConversation.Id, advice.Id })!;

        Assert.AreEqual(adviceBefore, JsonSerializer.Serialize(advice));
        Assert.AreEqual(ownerBefore, JsonSerializer.Serialize(ownerConversation));
        Assert.AreEqual(otherBefore, JsonSerializer.Serialize(otherConversation));
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public void RejectAdvice_OwnConversation_RejectsAndUpdatesPendingState(bool hasOtherPendingAdvice)
    {
        var conversation = CreateConversation("owner", AgentState.AwaitingApproval);
        var adviceService = new AdviceService();
        var advice = CreateAdvice(adviceService, conversation);
        var remaining = hasOtherPendingAdvice ? CreateAdvice(adviceService, conversation) : null;
        var service = CreateAgentService(adviceService, conversation);
        var messagesBefore = conversation.Messages.ToArray();
        var contentBefore = conversation.DocumentContent;
        var lastActivityBefore = conversation.LastActivity;
        var beforeCall = DateTime.UtcNow;

        service.RejectAdvice(conversation.Id, advice.Id);

        Assert.AreEqual(AdviceStatus.Rejected, advice.Status);
        Assert.IsFalse(conversation.PendingAdviceIds.Contains(advice.Id));
        Assert.AreEqual(hasOtherPendingAdvice ? AgentState.AwaitingApproval : AgentState.Completed,
            conversation.State);
        Assert.IsTrue(conversation.LastActivity > lastActivityBefore);
        Assert.IsTrue(conversation.LastActivity >= beforeCall);
        Assert.IsTrue(conversation.LastActivity <= DateTime.UtcNow);
        Assert.AreEqual(contentBefore, conversation.DocumentContent);
        Assert.AreEqual(messagesBefore.Length + 1, conversation.Messages.Count);
        CollectionAssert.AreEqual(messagesBefore, conversation.Messages.Take(messagesBefore.Length).ToArray());
        var toolReply = conversation.Messages[^1];
        Assert.AreEqual("tool", toolReply.Role);
        Assert.AreEqual(advice.ToolCallId, toolReply.ToolCallId);
        Assert.AreEqual("REJECTED: User rejected this change. Do NOT retry the same edit. Ask the user what they want instead.",
            toolReply.Content);
        if (remaining != null)
        {
            Assert.AreEqual(AdviceStatus.Pending, remaining.Status);
            CollectionAssert.AreEqual(new[] { remaining.Id }, conversation.PendingAdviceIds);
        }
        else
        {
            Assert.AreEqual(0, conversation.PendingAdviceIds.Count);
        }
    }

    private static async Task AssertContinuationRejected(AgentConversation conversation, string userId)
    {
        var before = JsonSerializer.Serialize(conversation);
        var agent = new FakeAgentService(conversation);
        using var users = CreateUserManager();
        var controller = CreateController(agent, users, userId);

        var result = await controller.SendMessage(new SendMessageRequest
        {
            ConversationId = conversation.Id,
            Message = "Continue editing",
            FullDocumentContent = "Untrusted editor content"
        });

        Assert.IsInstanceOfType<BadRequestObjectResult>(result);
        Assert.AreEqual(before, JsonSerializer.Serialize(conversation));
        Assert.AreEqual(0, agent.ContinueCalls);
    }

    private static AgentConversation CreateConversation(string userId, AgentState state) => new()
    {
        UserId = userId,
        DocumentId = Guid.NewGuid(),
        DocumentContent = "Original document content",
        State = state,
        LastActivity = DateTime.UtcNow.AddMinutes(-5),
        Messages = [new ToolMessagesItem { Role = "user", Content = "Original message" }]
    };

    private static Advice CreateAdvice(AdviceService service, AgentConversation conversation)
    {
        var advice = service.Create(conversation.Id, "ReplaceText", "Replace text", "Edit document",
            new Dictionary<string, object?> { ["oldString"] = "Original", ["newString"] = "Edited" },
            "Original -> Edited", $"tool-{Guid.NewGuid()}",
            documentContentSnapshot: conversation.DocumentContent);
        conversation.PendingAdviceIds.Add(advice.Id);
        return advice;
    }

    private static AgentService CreateAgentService(AdviceService adviceService,
        params AgentConversation[] conversations)
    {
        // These synchronous paths must never use a model, scope or background queue.
        // Null dependencies fail immediately if an invalid approval reaches the queue.
        var service = new AgentService(null!, null!, adviceService, null!, null!, NullLogger<AgentService>.Instance);
        var field = typeof(AgentService).GetField("_conversations", BindingFlags.Instance | BindingFlags.NonPublic);
        Assert.IsNotNull(field);
        var stored = (ConcurrentDictionary<Guid, AgentConversation>)field.GetValue(service)!;
        foreach (var conversation in conversations)
        {
            stored[conversation.Id] = conversation;
        }
        return service;
    }

    private static void DecideAdvice(AgentService service, Guid conversationId, Guid adviceId, bool approve)
    {
        if (approve)
            service.ApproveAdvice(conversationId, adviceId);
        else
            service.RejectAdvice(conversationId, adviceId);
    }

    private sealed class FakeClock(DateTimeOffset initial) : TimeProvider
    {
        private DateTimeOffset _now = initial;
        public override DateTimeOffset GetUtcNow() => _now;
        public void Advance(TimeSpan delta) => _now += delta;
    }

    [TestMethod]
    public void AgentRequestLimiter_AllowsTwentyPerFifteenMinutesPerUserAndResetsAfterWindow()
    {
        var clock = new FakeClock(new DateTimeOffset(2026, 12, 10, 12, 0, 0, TimeSpan.Zero));
        var limiter = new AgentRequestLimiter(clock);

        for (var i = 0; i < 20; i++)
        {
            var result = limiter.TryAcquire("user-a");
            Assert.IsTrue(result.Allowed);
        }

        var blocked = limiter.TryAcquire("user-a");
        Assert.IsFalse(blocked.Allowed);
        Assert.IsNotNull(blocked.RetryAfter);
        Assert.IsTrue(blocked.RetryAfter.Value > TimeSpan.FromMinutes(14));

        // Different user is unaffected.
        Assert.IsTrue(limiter.TryAcquire("user-b").Allowed);

        // Still blocked at 14 minutes; allowed again after 15 minutes.
        clock.Advance(TimeSpan.FromMinutes(14));
        Assert.IsFalse(limiter.TryAcquire("user-a").Allowed);

        clock.Advance(TimeSpan.FromMinutes(1));
        Assert.IsTrue(limiter.TryAcquire("user-a").Allowed);
    }

    [TestMethod]
    public async Task SendMessage_ExceedingTwentyMessagesInFifteenMinutes_Returns429WithRetryAfter()
    {
        var clock = new FakeClock(new DateTimeOffset(2026, 12, 10, 12, 0, 0, TimeSpan.Zero));
        var limiter = new AgentRequestLimiter(clock);
        var conversation = CreateConversation("owner", AgentState.Completed);
        var agent = new FakeAgentService(conversation);
        using var users = CreateUserManager();
        var controller = CreateController(agent, users, "owner", limiter);

        for (var i = 0; i < 20; i++)
        {
            var ok = await controller.SendMessage(new SendMessageRequest
            {
                ConversationId = conversation.Id,
                Message = $"Turn {i}"
            });
            Assert.IsInstanceOfType<OkObjectResult>(ok);
        }

        var limited = await controller.SendMessage(new SendMessageRequest
        {
            ConversationId = conversation.Id,
            Message = "Turn 21"
        });

        Assert.IsInstanceOfType<ObjectResult>(limited);
        var objectResult = (ObjectResult)limited;
        Assert.AreEqual(StatusCodes.Status429TooManyRequests, objectResult.StatusCode);
        Assert.IsFalse(string.IsNullOrWhiteSpace(controller.Response.Headers.RetryAfter));
        var payload = JsonSerializer.SerializeToElement(objectResult.Value);
        Assert.AreEqual("RateLimited", payload.GetProperty("Code").GetString());
        Assert.IsTrue(payload.GetProperty("RetryAfterSeconds").GetInt32() > 0);
        Assert.AreEqual(20, agent.ContinueCalls);
    }

    [TestMethod]
    public void SearchRateLimiter_NormalizesIpv6ToSlash64AndPreservesIpv4AndLoopback()
    {
        Assert.AreEqual("unknown", SearchRateLimiter.NormalizeIpForRateLimit(null));
        Assert.AreEqual("203.0.113.10", SearchRateLimiter.NormalizeIpForRateLimit(IPAddress.Parse("203.0.113.10")));
        Assert.AreEqual("203.0.113.10", SearchRateLimiter.NormalizeIpForRateLimit(IPAddress.Parse("::ffff:203.0.113.10")));
        Assert.AreEqual("::1", SearchRateLimiter.NormalizeIpForRateLimit(IPAddress.IPv6Loopback));

        var key1 = SearchRateLimiter.NormalizeIpForRateLimit(IPAddress.Parse("2001:db8:abcd:12::1"));
        var key2 = SearchRateLimiter.NormalizeIpForRateLimit(IPAddress.Parse("2001:db8:abcd:12:ffff:eeee:dddd:cccc"));
        var other = SearchRateLimiter.NormalizeIpForRateLimit(IPAddress.Parse("2001:db8:abcd:13::1"));

        Assert.AreEqual("2001:db8:abcd:12::/64", key1);
        Assert.AreEqual(key1, key2);
        Assert.AreNotEqual(key1, other);
    }

    private static AgentController CreateController(
        IAgentService agent,
        UserManager<User> users,
        string userId,
        AgentRequestLimiter? limiter = null)
    {
        // Continuation must not need a database or an advice service.
        return new AgentController(agent, null!, null!, users, limiter ?? new AgentRequestLimiter())
        {
            ControllerContext = new ControllerContext
            {
                HttpContext = new DefaultHttpContext
                {
                    User = new ClaimsPrincipal(new ClaimsIdentity(
                        [new Claim(ClaimTypes.NameIdentifier, userId)], "Test"))
                }
            }
        };
    }

    private static UserManager<User> CreateUserManager() => new(
        new UnusedUserStore(), Options.Create(new IdentityOptions()), new PasswordHasher<User>(),
        [], [], new UpperInvariantLookupNormalizer(), new IdentityErrorDescriber(), null!,
        NullLogger<UserManager<User>>.Instance);

    private sealed class UnusedUserStore : IUserStore<User>
    {
        public void Dispose() { }
        public Task<string> GetUserIdAsync(User user, CancellationToken cancellationToken) => throw new NotSupportedException();
        public Task<string?> GetUserNameAsync(User user, CancellationToken cancellationToken) => throw new NotSupportedException();
        public Task SetUserNameAsync(User user, string? userName, CancellationToken cancellationToken) => throw new NotSupportedException();
        public Task<string?> GetNormalizedUserNameAsync(User user, CancellationToken cancellationToken) => throw new NotSupportedException();
        public Task SetNormalizedUserNameAsync(User user, string? normalizedName, CancellationToken cancellationToken) => throw new NotSupportedException();
        public Task<IdentityResult> CreateAsync(User user, CancellationToken cancellationToken) => throw new NotSupportedException();
        public Task<IdentityResult> UpdateAsync(User user, CancellationToken cancellationToken) => throw new NotSupportedException();
        public Task<IdentityResult> DeleteAsync(User user, CancellationToken cancellationToken) => throw new NotSupportedException();
        public Task<User?> FindByIdAsync(string userId, CancellationToken cancellationToken) => throw new NotSupportedException();
        public Task<User?> FindByNameAsync(string normalizedUserName, CancellationToken cancellationToken) => throw new NotSupportedException();
    }

    private sealed class FakeAgentService(AgentConversation? conversation) : IAgentService
    {
        public int ContinueCalls { get; private set; }
        public Guid? ContinuedId { get; private set; }
        public string? ContinuedUserId { get; private set; }
        public string? ContinuedMessage { get; private set; }
        public string? ContentWhenContinued { get; private set; }

        public AgentConversation? GetConversation(Guid conversationId) =>
            conversation?.Id == conversationId ? conversation : null;

        public List<AgentConversationSummary> ListConversations(string userId) => [];

        public Guid? ContinueRun(Guid conversationId, string userId, string userMessage)
        {
            ContinueCalls++;
            ContinuedId = conversationId;
            ContinuedUserId = userId;
            ContinuedMessage = userMessage;
            ContentWhenContinued = conversation?.DocumentContent;
            return conversationId;
        }

        public Task<Guid> StartRun(
            string userId,
            Guid documentId,
            string documentContent,
            string? documentTitle,
            string userMessage,
            bool canEditDocument = true,
            bool isPublicContextDocument = false) => throw new NotSupportedException();
        public void ApproveAdvice(Guid conversationId, Guid adviceId, string? latestDocumentContent = null) => throw new NotSupportedException();
        public void RejectAdvice(Guid conversationId, Guid adviceId) => throw new NotSupportedException();
        public bool StopTurn(Guid conversationId, string userId) => throw new NotSupportedException();
        public bool DeleteConversation(Guid conversationId, string userId) => throw new NotSupportedException();
        public void CancelRun(Guid conversationId) => throw new NotSupportedException();
        public string GetUpdatedDocumentContent(Guid conversationId) => throw new NotSupportedException();
    }
}
