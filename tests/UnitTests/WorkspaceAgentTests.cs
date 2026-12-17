using System.Collections.Concurrent;
using System.Reflection;
using Aiursoft.Canon.TaskQueue;
using Aiursoft.MarkToHtml.Controllers;
using Aiursoft.MarkToHtml.Entities;
using Aiursoft.MarkToHtml.InMemory;
using Aiursoft.MarkToHtml.Services;
using Aiursoft.MarkToHtml.Services.Agent;
using Aiursoft.MarkToHtml.Services.Tools;
using Aiursoft.WebTools.Attributes;
using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;

namespace Aiursoft.MarkToHtml.Tests.UnitTests;

[TestClass]
public class WorkspaceAgentTests
{
    private static ServiceProvider CreateInMemoryServices(string dbName)
    {
        var services = new ServiceCollection();
        services.AddDbContext<InMemoryContext>(opt =>
            opt.UseInMemoryDatabase(dbName));
        services.AddScoped<TemplateDbContext>(sp => sp.GetRequiredService<InMemoryContext>());
        services.AddMemoryCache();
        services.AddDataProtection();
        services.AddHttpClient();
        services.AddSingleton<IConfiguration>(new ConfigurationBuilder().Build());
        services.AddLogging();
        services.AddTaskQueueEngine();
        services.AddSingleton<DocumentEmbeddingCache>();
        services.AddScoped<DocumentAccessService>();
        services.AddScoped<DocumentVectorSearchService>();
        services.AddScoped<CurrentUserService>();
        services.AddScoped<DocumentReadTools>();
        services.AddScoped<DocumentEditTools>();
        services.AddScoped<WorkspaceSearchTools>();
        services.AddScoped<GlobalSettingsService>(sp => new GlobalSettingsService(
            sp.GetRequiredService<TemplateDbContext>(),
            sp.GetRequiredService<IConfiguration>(),
            null!,
            sp.GetRequiredService<Microsoft.Extensions.Caching.Memory.IMemoryCache>(),
            sp.GetRequiredService<Microsoft.AspNetCore.DataProtection.IDataProtectionProvider>(),
            NullLogger<GlobalSettingsService>.Instance));
        return services.BuildServiceProvider();
    }

    private static async Task<(Guid OwnDocId, Guid OtherPrivateDocId, Guid OtherPublicDocId, Guid UserSharedReadOnlyId, Guid RoleSharedEditableId)> SeedWorkspaceAsync(
        TemplateDbContext db, string userA, string userB, string roleId)
    {
        db.Users.AddRange(
            new User { Id = userA, UserName = "alice", DisplayName = "Alice" },
            new User { Id = userB, UserName = "bob", DisplayName = "Bob" });
        db.Roles.Add(new IdentityRole { Id = roleId, Name = "Editors", NormalizedName = "EDITORS" });
        db.UserRoles.Add(new IdentityUserRole<string> { UserId = userA, RoleId = roleId });

        var ownDoc = new MarkdownDocument
        {
            Id = Guid.NewGuid(),
            Title = "Alice Architecture Notes",
            Content = "# Architecture\nUses PostgreSQL and Redis for caching.",
            UserId = userA,
            IsPublic = false
        };
        var otherPrivateDoc = new MarkdownDocument
        {
            Id = Guid.NewGuid(),
            Title = "Bob Secret Salary Plan",
            Content = "# Confidential\nBob private architecture secret token XYZ-999.",
            UserId = userB,
            IsPublic = false
        };
        var otherPublicDoc = new MarkdownDocument
        {
            Id = Guid.NewGuid(),
            Title = "Bob Unshared Public Blog",
            Content = "# Public Blog\nArchitecture thoughts published publicly without sharing with Alice.",
            UserId = userB,
            IsPublic = true
        };
        var userSharedReadOnly = new MarkdownDocument
        {
            Id = Guid.NewGuid(),
            Title = "Shared Runbook ReadOnly",
            Content = "# Runbook\nArchitecture deployment steps for production.",
            UserId = userB,
            IsPublic = false
        };
        var roleSharedEditable = new MarkdownDocument
        {
            Id = Guid.NewGuid(),
            Title = "Team Architecture Spec",
            Content = "# Team Spec\nShared editable architecture blueprint.",
            UserId = userB,
            IsPublic = false
        };

        db.MarkdownDocuments.AddRange(ownDoc, otherPrivateDoc, otherPublicDoc, userSharedReadOnly, roleSharedEditable);
        db.DocumentShares.AddRange(
            new DocumentShare
            {
                DocumentId = userSharedReadOnly.Id,
                SharedWithUserId = userA,
                Permission = SharePermission.ReadOnly
            },
            new DocumentShare
            {
                DocumentId = roleSharedEditable.Id,
                SharedWithRoleId = roleId,
                Permission = SharePermission.Editable
            });
        await db.SaveChangesAsync();

        return (ownDoc.Id, otherPrivateDoc.Id, otherPublicDoc.Id, userSharedReadOnly.Id, roleSharedEditable.Id);
    }

    [TestMethod]
    public async Task WorkspaceSearchTools_StrictlyEnforcesOwnAndSharedBoundary()
    {
        using var sp = CreateInMemoryServices($"ws-boundary-{Guid.NewGuid()}");
        using var scope = sp.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<TemplateDbContext>();
        const string alice = "alice-id";
        const string bob = "bob-id";
        const string roleId = "role-editors";
        var (ownId, privateId, publicId, sharedRoId, sharedEditId) = await SeedWorkspaceAsync(db, alice, bob, roleId);

        var currentUser = scope.ServiceProvider.GetRequiredService<CurrentUserService>();
        currentUser.UserId = alice;
        var tools = scope.ServiceProvider.GetRequiredService<WorkspaceSearchTools>();

        // 1. Search must include own + user-shared + role-shared, and NEVER Bob's private or unshared public docs
        var searchResult = await tools.SearchAccessibleDocuments("Architecture", maxResults: 10);
        StringAssert.Contains(searchResult, ownId.ToString());
        StringAssert.Contains(searchResult, sharedRoId.ToString());
        StringAssert.Contains(searchResult, sharedEditId.ToString());
        Assert.IsFalse(searchResult.Contains(privateId.ToString()), "Must NOT leak another user's private document.");
        Assert.IsFalse(searchResult.Contains("XYZ-999"), "Must NOT leak private content.");
        Assert.IsFalse(searchResult.Contains(publicId.ToString()), "Must NOT include unshared public documents in workspace search.");

        // 2. Listing folders & documents must obey the exact same boundary
        var listResult = await tools.ListMyFoldersAndDocuments();
        StringAssert.Contains(listResult, ownId.ToString());
        StringAssert.Contains(listResult, sharedRoId.ToString());
        StringAssert.Contains(listResult, sharedEditId.ToString());
        Assert.IsFalse(listResult.Contains(privateId.ToString()));
        Assert.IsFalse(listResult.Contains(publicId.ToString()));

        // 3. ReadDocument must reject Bob's private doc and unshared public doc (when not active public context)
        var privateRead = await tools.ReadDocument(privateId.ToString());
        StringAssert.Contains(privateRead, "not found or you do not have permission");
        Assert.IsFalse(privateRead.Contains("XYZ-999"));

        var unsharedPublicRead = await tools.ReadDocument(publicId.ToString());
        StringAssert.Contains(unsharedPublicRead, "not found or you do not have permission");

        // 4. ReadDocument allows reading the active public context doc ONLY when it is the open context doc
        currentUser.DocumentId = publicId;
        currentUser.IsPublicContextDocument = true;
        var activePublicRead = await tools.ReadDocument(publicId.ToString());
        StringAssert.Contains(activePublicRead, "Bob Unshared Public Blog");
        StringAssert.Contains(activePublicRead, "Read-only reference");

        // 5. ReadDocument still rejects private doc even when IsPublicContextDocument is true
        var stillDenied = await tools.ReadDocument(privateId.ToString());
        StringAssert.Contains(stillDenied, "not found or you do not have permission");
    }

    [TestMethod]
    public async Task AgentService_ReadOnlyMode_HidesAndBlocksWriteTools()
    {
        using var sp = new ServiceCollection().BuildServiceProvider();
        var client = new ScriptedClient(sp.GetRequiredService<IServiceScopeFactory>(), index => index == 0
            ? new ClaudeResponse
            {
                Content = [ClaudeContentBlock.ToolUse("w-1", "ReplaceText", new() { ["oldString"] = "a", ["newString"] = "b" })]
            }
            : new ClaudeResponse
            {
                Content = [ClaudeContentBlock.TextBlock("Understood, I cannot edit in read-only mode.")]
            });

        var advice = new AdviceService();
        var service = new AgentService(null!, new ToolRegistry(sp), advice, client,
            sp.GetRequiredService<IServiceScopeFactory>(), NullLogger<AgentService>.Instance);

        var conversation = new AgentConversation
        {
            UserId = "alice",
            DocumentId = Guid.Empty,
            DocumentContent = string.Empty,
            CanEditDocument = false,
            Messages =
            [
                new ToolMessagesItem { Role = "system", Content = "sys" },
                new ToolMessagesItem { Role = "user", Content = "Please edit something" }
            ]
        };
        RegisterConversation(service, conversation);

        await RunSession(service, conversation.Id);

        // Write tools and active-doc-only tools must NOT be exposed in workspace mode
        var sentTools = client.Requests[0].Tools!.Select(t => t.Name).ToList();
        Assert.IsFalse(sentTools.Contains("ReplaceText"), "ReplaceText must not be exposed in read-only mode.");
        Assert.IsFalse(sentTools.Contains("ReadFullDocument"), "ReadFullDocument must not be exposed when no document is open.");
        Assert.IsTrue(sentTools.Contains("SearchAccessibleDocuments"));
        Assert.IsTrue(sentTools.Contains("ListMyFoldersAndDocuments"));
        Assert.IsTrue(sentTools.Contains("ReadDocument"));

        // Hallucinated ReplaceText call must be blocked server-side without creating advice
        Assert.AreEqual(AgentState.Completed, conversation.State);
        Assert.AreEqual(0, advice.GetPendingForConversation(conversation.Id).Count);
        var toolMsg = conversation.Messages.Single(m => m.Role == "tool");
        StringAssert.Contains(toolMsg.Content!, "read-only mode");
    }

    [TestMethod]
    public async Task ExecuteAdvice_RevokedPermission_RejectsAndPreservesDb()
    {
        using var sp = CreateInMemoryServices($"ws-revoke-{Guid.NewGuid()}");
        var docId = Guid.NewGuid();
        const string alice = "alice";
        const string bob = "bob";

        using (var seedScope = sp.CreateScope())
        {
            var db = seedScope.ServiceProvider.GetRequiredService<TemplateDbContext>();
            db.MarkdownDocuments.Add(new MarkdownDocument
            {
                Id = docId,
                Title = "Shared Doc",
                Content = "Original paragraph",
                UserId = bob
            });
            // Share was already revoked (no DocumentShare row for alice)
            await db.SaveChangesAsync();
        }

        var client = new ScriptedClient(sp.GetRequiredService<IServiceScopeFactory>(), index => index == 0
            ? new ClaudeResponse
            {
                Content = [ClaudeContentBlock.ToolUse("tc-1", "ReplaceText", new() { ["oldString"] = "Original", ["newString"] = "Hacked" })]
            }
            : new ClaudeResponse
            {
                Content = [ClaudeContentBlock.TextBlock("Done")]
            });
        var adviceService = new AdviceService();
        var service = new AgentService(sp.GetRequiredService<ServiceTaskQueue>(), new ToolRegistry(sp), adviceService, client,
            sp.GetRequiredService<IServiceScopeFactory>(), NullLogger<AgentService>.Instance);

        var conversation = new AgentConversation
        {
            UserId = alice,
            DocumentId = docId,
            DocumentContent = "Original paragraph",
            CanEditDocument = true,
            Messages =
            [
                new ToolMessagesItem { Role = "system", Content = "sys" },
                new ToolMessagesItem { Role = "user", Content = "Edit it" }
            ]
        };
        RegisterConversation(service, conversation);

        await RunSession(service, conversation.Id);
        var advice = adviceService.GetPendingForConversation(conversation.Id).Single();

        service.ApproveAdvice(conversation.Id, advice.Id);
        await DrainDecisions(sp);

        Assert.AreEqual(AdviceStatus.Failed, advice.Status);
        StringAssert.Contains(advice.Error!, "Permission denied");
        Assert.IsFalse(conversation.CanEditDocument);
        Assert.AreEqual(1, client.Requests.Count, "Should not resume LLM loop after permission revocation.");

        using var verifyScope = sp.CreateScope();
        var verifyDb = verifyScope.ServiceProvider.GetRequiredService<TemplateDbContext>();
        var persisted = await verifyDb.MarkdownDocuments.FindAsync(docId);
        Assert.AreEqual("Original paragraph", persisted!.Content);
    }

    [TestMethod]
    public async Task ExecuteAdvice_ConcurrentManualEdit_PreservesUnrelatedChangesAndDetectsConflict()
    {
        using var sp = CreateInMemoryServices($"ws-concurrency-{Guid.NewGuid()}");
        var docId = Guid.NewGuid();
        const string alice = "alice";

        using (var seedScope = sp.CreateScope())
        {
            var db = seedScope.ServiceProvider.GetRequiredService<TemplateDbContext>();
            db.MarkdownDocuments.Add(new MarkdownDocument
            {
                Id = docId,
                Title = "My Doc",
                Content = "Intro original\n\nMiddle section\n\nFooter original",
                UserId = alice
            });
            await db.SaveChangesAsync();
        }

        var client = new ScriptedClient(sp.GetRequiredService<IServiceScopeFactory>(), index => index switch
        {
            0 => new ClaudeResponse
            {
                Content = [ClaudeContentBlock.ToolUse("tc-1", "ReplaceText", new() { ["oldString"] = "Footer original", ["newString"] = "Footer updated by AI" })]
            },
            1 => new ClaudeResponse
            {
                Content = [ClaudeContentBlock.ToolUse("tc-2", "ReplaceText", new() { ["oldString"] = "Middle section", ["newString"] = "AI middle" })]
            },
            _ => new ClaudeResponse
            {
                Content = [ClaudeContentBlock.TextBlock("Applied!")]
            }
        });
        var adviceService = new AdviceService();
        var service = new AgentService(sp.GetRequiredService<ServiceTaskQueue>(), new ToolRegistry(sp), adviceService, client,
            sp.GetRequiredService<IServiceScopeFactory>(), NullLogger<AgentService>.Instance);

        var conversation = new AgentConversation
        {
            UserId = alice,
            DocumentId = docId,
            DocumentContent = "Intro original\n\nMiddle section\n\nFooter original",
            CanEditDocument = true,
            Messages =
            [
                new ToolMessagesItem { Role = "system", Content = "sys" },
                new ToolMessagesItem { Role = "user", Content = "Update footer and middle" }
            ]
        };
        RegisterConversation(service, conversation);

        // Case 1: User edited Intro manually before clicking Approve on Footer change -> BOTH preserved!
        await RunSession(service, conversation.Id);
        var advice1 = adviceService.GetPendingForConversation(conversation.Id).Single();

        var liveWithManualIntro = "Intro edited by user\n\nMiddle section\n\nFooter original";
        service.ApproveAdvice(conversation.Id, advice1.Id, liveWithManualIntro);
        await DrainDecisions(sp);

        Assert.AreEqual(AdviceStatus.Executed, advice1.Status);
        Assert.AreEqual("Intro edited by user\n\nMiddle section\n\nFooter updated by AI", conversation.DocumentContent);
        Assert.IsTrue(conversation.DocumentContentUpdated);

        using (var checkScope = sp.CreateScope())
        {
            var db = checkScope.ServiceProvider.GetRequiredService<TemplateDbContext>();
            var persisted = await db.MarkdownDocuments.FindAsync(docId);
            Assert.AreEqual("Intro edited by user\n\nMiddle section\n\nFooter updated by AI", persisted!.Content);
        }

        // Case 2: User edited the exact same target text before approving -> Conflict detected, DB untouched!
        var advice2 = adviceService.GetPendingForConversation(conversation.Id).Single();
        var conflictingLive = "Intro edited by user\n\nUser rewrote middle completely\n\nFooter updated by AI";
        service.ApproveAdvice(conversation.Id, advice2.Id, conflictingLive);
        await DrainDecisions(sp);

        Assert.AreEqual(AdviceStatus.Failed, advice2.Status);
        StringAssert.Contains(advice2.Error!, "Conflict");
        Assert.AreEqual(conflictingLive, conversation.DocumentContent);

        using (var checkScope = sp.CreateScope())
        {
            var db = checkScope.ServiceProvider.GetRequiredService<TemplateDbContext>();
            var persisted = await db.MarkdownDocuments.FindAsync(docId);
            Assert.AreEqual("Intro edited by user\n\nMiddle section\n\nFooter updated by AI", persisted!.Content);
        }
    }

    [TestMethod]
    public async Task ExecuteAdvice_RapidMultiAdviceWithStaleClientSnapshot_PreservesBothEditsAndResumesOnce()
    {
        using var sp = CreateInMemoryServices($"ws-multi-advice-{Guid.NewGuid()}");
        var docId = Guid.NewGuid();
        const string alice = "alice";
        const string initialContent = "# Deploy Guide\n\nTimeout: 30s\n\nAlerts: email only";

        using (var seedScope = sp.CreateScope())
        {
            var db = seedScope.ServiceProvider.GetRequiredService<TemplateDbContext>();
            db.MarkdownDocuments.Add(new MarkdownDocument
            {
                Id = docId,
                Title = "Deploy Guide",
                Content = initialContent,
                UserId = alice
            });
            await db.SaveChangesAsync();
        }

        var client = new ScriptedClient(sp.GetRequiredService<IServiceScopeFactory>(), index => index == 0
            ? new ClaudeResponse
            {
                Content =
                [
                    ClaudeContentBlock.ToolUse("tc-1", "ReplaceText", new() { ["oldString"] = "Timeout: 30s", ["newString"] = "Timeout: 10s" }),
                    ClaudeContentBlock.ToolUse("tc-2", "ReplaceText", new() { ["oldString"] = "Alerts: email only", ["newString"] = "Alerts: AlertCenter" })
                ]
            }
            : new ClaudeResponse
            {
                Content = [ClaudeContentBlock.TextBlock("Both edits applied!")]
            });
        var adviceService = new AdviceService();
        var service = new AgentService(sp.GetRequiredService<ServiceTaskQueue>(), new ToolRegistry(sp), adviceService, client,
            sp.GetRequiredService<IServiceScopeFactory>(), NullLogger<AgentService>.Instance);

        var conversation = new AgentConversation
        {
            UserId = alice,
            DocumentId = docId,
            DocumentContent = initialContent,
            CanEditDocument = true,
            Messages =
            [
                new ToolMessagesItem { Role = "system", Content = "sys" },
                new ToolMessagesItem { Role = "user", Content = "Apply both edits" }
            ]
        };
        RegisterConversation(service, conversation);

        await RunSession(service, conversation.Id);
        var pending = adviceService.GetPendingForConversation(conversation.Id);
        var advice1 = pending.Single(a => a.ToolCallId == "tc-1");
        var advice2 = pending.Single(a => a.ToolCallId == "tc-2");

        // User rapidly approves BOTH before Monaco polls Advice 1's update, so both requests carry the stale initialContent
        service.ApproveAdvice(conversation.Id, advice1.Id, initialContent);
        service.ApproveAdvice(conversation.Id, advice2.Id, initialContent);

        var queue = sp.GetRequiredService<ServiceTaskQueue>();
        var queued = queue.GetPendingTasks().ToArray();
        Assert.AreEqual(2, queued.Length);
        IServiceProvider executionServices = sp;
        await Task.WhenAll(queued.Select(t => t.TaskAction(executionServices)));

        Assert.AreEqual(AdviceStatus.Executed, advice1.Status);
        Assert.AreEqual(AdviceStatus.Executed, advice2.Status);
        StringAssert.Contains(conversation.DocumentContent, "Timeout: 10s");
        StringAssert.Contains(conversation.DocumentContent, "Alerts: AlertCenter");
        Assert.AreEqual(2, client.Requests.Count, "Agent session must resume exactly once after all approved advices settle.");

        using var verifyScope = sp.CreateScope();
        var verifyDb = verifyScope.ServiceProvider.GetRequiredService<TemplateDbContext>();
        var persisted = await verifyDb.MarkdownDocuments.FindAsync(docId);
        StringAssert.Contains(persisted!.Content, "Timeout: 10s");
        StringAssert.Contains(persisted.Content, "Alerts: AlertCenter");
    }

    [TestMethod]
    public void AgentController_UsesActionLevelRateLimitsWithoutClassLevelBottleneck()
    {
        var controllerType = typeof(AgentController);
        var classLimit = controllerType.GetCustomAttribute<LimitPerMin>();
        Assert.IsNull(classLimit, "Class-level [LimitPerMin] bottlenecks high-frequency Status polling.");

        var statusLimitData = controllerType.GetMethod(nameof(AgentController.Status))!
            .GetCustomAttributesData()
            .SingleOrDefault(a => a.AttributeType == typeof(LimitPerMin));
        Assert.IsNotNull(statusLimitData);
        Assert.IsGreaterThanOrEqualTo(240, (int)statusLimitData.ConstructorArguments[0].Value!);
    }

    [TestMethod]
    public void ConversationListingAndDeletion_ScopedToOwner()
    {
        var adviceService = new AdviceService();
        var service = new AgentService(null!, null!, adviceService, null!, null!, NullLogger<AgentService>.Instance);

        var c1 = new AgentConversation
        {
            UserId = "alice",
            DocumentTitle = "Doc 1",
            State = AgentState.Completed,
            LastActivity = DateTime.UtcNow.AddMinutes(-2),
            Messages = [new ToolMessagesItem { Role = "user", Content = "First question" }]
        };
        var c2 = new AgentConversation
        {
            UserId = "bob",
            DocumentTitle = "Doc 2",
            State = AgentState.Completed,
            LastActivity = DateTime.UtcNow,
            Messages = [new ToolMessagesItem { Role = "user", Content = "Bob question" }]
        };
        RegisterConversation(service, c1);
        RegisterConversation(service, c2);

        var aliceList = service.ListConversations("alice");
        Assert.AreEqual(1, aliceList.Count);
        Assert.AreEqual(c1.Id, aliceList[0].ConversationId);
        Assert.AreEqual("First question", aliceList[0].Title);

        // Bob cannot delete Alice's conversation
        Assert.IsFalse(service.DeleteConversation(c1.Id, "bob"));
        Assert.IsNotNull(service.GetConversation(c1.Id));

        // Alice can delete her own
        Assert.IsTrue(service.DeleteConversation(c1.Id, "alice"));
        Assert.IsNull(service.GetConversation(c1.Id));
    }

    private static void RegisterConversation(AgentService service, AgentConversation conversation)
    {
        var field = typeof(AgentService).GetField("_conversations", BindingFlags.Instance | BindingFlags.NonPublic)!;
        ((ConcurrentDictionary<Guid, AgentConversation>)field.GetValue(service)!)[conversation.Id] = conversation;
    }

    private static Task RunSession(AgentService service, Guid conversationId) =>
        (Task)typeof(AgentService).GetMethod("ExecuteSession", BindingFlags.Instance | BindingFlags.NonPublic)!
            .Invoke(service, [conversationId])!;

    private static async Task DrainDecisions(IServiceProvider sp)
    {
        var queue = sp.GetRequiredService<ServiceTaskQueue>();
        foreach (var task in queue.GetPendingTasks().ToArray())
        {
            await task.TaskAction(sp);
        }
    }

    private sealed class ScriptedClient(IServiceScopeFactory scopes, Func<int, ClaudeResponse> respond)
        : ClaudeClient(scopes, NullLogger<ClaudeClient>.Instance)
    {
        public List<ClaudeRequest> Requests { get; } = [];

        public override Task<ClaudeResponse> SendAsync(string systemPrompt, List<ClaudeMessage> messages,
            List<ClaudeTool>? tools, CancellationToken ct = default, int maxTokens = 4096)
        {
            var request = new ClaudeRequest { System = systemPrompt, Messages = messages, Tools = tools, MaxTokens = maxTokens };
            Requests.Add(request);
            return Task.FromResult(respond(Requests.Count - 1));
        }
    }
}
