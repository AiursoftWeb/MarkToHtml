using System.Diagnostics;
using Aiursoft.AgentKit;
using Aiursoft.AgentKit.AgentRunner;
using Aiursoft.AgentKit.Evaluator;
using Aiursoft.MarkToHtml.Configuration;
using Aiursoft.MarkToHtml.Entities;
using Aiursoft.MarkToHtml.InMemory;
using Aiursoft.MarkToHtml.Services;
using Aiursoft.MarkToHtml.Services.Agent;
using Aiursoft.MarkToHtml.Services.Tools;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Newtonsoft.Json.Linq;

namespace Aiursoft.MarkToHtml.AgentExam;

public sealed record BaselineExamAttemptOptions
{
    public required ClaudeClient ModelClient { get; init; }
    public IReadOnlySet<string>? EnabledToolNames { get; init; }
    public string? SystemPromptOverride { get; init; }
}

public sealed record BaselineExamAttemptResult(
    EvaluationCaseResult CaseResult,
    TimeSpan Elapsed);

public sealed class BaselineExamAdapter
{
    private const int MaxApprovalResolutionsPerStep = 20;

    public static async Task<BaselineExamAttemptResult> RunAsync(
        BaselineExamScenario scenario,
        BaselineExamAttemptOptions options,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(scenario);
        ArgumentNullException.ThrowIfNull(options);
        BaselineScenarioLoader.Validate(scenario);

        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        deadline.CancelAfter(TimeSpan.FromSeconds(scenario.TimeoutSeconds));
        var totalClock = Stopwatch.StartNew();

        var expectedCase = BaselineScenarioLoader.ToCase(scenario);
        var stepEvidences = new List<EvaluationStepEvidence>();

        using var provider = BuildIsolatedServices(options.SystemPromptOverride);
        try
        {
            var aliases = await SeedScenarioAsync(provider, scenario, deadline.Token);
            var scopes = provider.GetRequiredService<IServiceScopeFactory>();
            var registry = new ToolRegistry(provider);
            var adviceService = new AdviceService();
            var enabledTools = options.EnabledToolNames ??
                               ToolRegistry.GetRegisteredToolNames().ToHashSet(StringComparer.Ordinal);

            AgentConversation? activeConversation = null;
            AgentSessionFacade? activeSession = null;

            for (var stepIndex = 0; stepIndex < scenario.Steps.Count; stepIndex++)
            {
                deadline.Token.ThrowIfCancellationRequested();
                var step = scenario.Steps[stepIndex];
                var stepClock = Stopwatch.StartNew();

                var realUserId = aliases.Users[step.UserId];
                var hasDoc = step.DocumentId != null;
                var realDocId = hasDoc ? aliases.Documents[step.DocumentId!] : Guid.Empty;

                var decision = step.AutoApproveWrites == "Reject"
                    ? ApprovalDecision.Reject
                    : ApprovalDecision.Execute;

                OrderedAgentRunResult runResult;
                if (step.ContinueConversation && activeSession != null && activeConversation != null)
                {
                    runResult = await activeSession.ContinueAsync(
                        realUserId,
                        step.UserMessage,
                        step.UpdatedEditorContent);
                }
                else
                {
                    activeConversation = await BuildConversationAsync(
                        provider,
                        realUserId,
                        realDocId,
                        step,
                        deadline.Token);
                    activeSession = new AgentSessionFacade(
                        activeConversation,
                        options.ModelClient,
                        scopes,
                        registry,
                        adviceService,
                        enabledTools);
                    runResult = await activeSession.StartAsync();
                }

                var approvedWrites = 0;
                var rejectedWrites = 0;
                var resolutions = 0;
                while (runResult.Outcome == OrderedAgentRunOutcome.AwaitingApproval &&
                       activeConversation.PendingAdviceIds.Count > 0 &&
                       resolutions < MaxApprovalResolutionsPerStep)
                {
                    deadline.Token.ThrowIfCancellationRequested();
                    var adviceId = activeConversation.PendingAdviceIds[0];
                    if (decision == ApprovalDecision.Execute) approvedWrites++;
                    else rejectedWrites++;
                    resolutions++;
                    runResult = await activeSession.ResolveAsync(adviceId, decision);
                }

                stepClock.Stop();
                var runtimeSnapshot = await activeSession.GetRuntimeSnapshotAsync();
                var baseEvidence = AgentSessionEvidenceAdapter.ToStepEvidence(stepIndex, runtimeSnapshot);
                var domainState = await BuildDomainStateSnapshotAsync(
                    provider,
                    aliases,
                    activeConversation,
                    runResult,
                    approvedWrites,
                    rejectedWrites,
                    deadline.Token);

                // Merge canonical adapter metadata with domain state snapshot
                if (baseEvidence.State is JObject baseState)
                {
                    foreach (var prop in baseState.Properties())
                    {
                        if (!domainState.ContainsKey(prop.Name))
                        {
                            domainState[prop.Name] = prop.Value.DeepClone();
                        }
                    }
                }

                stepEvidences.Add(baseEvidence with
                {
                    SubjectId = step.UserId,
                    ContextId = step.DocumentId ?? "workspace",
                    State = domainState,
                    Elapsed = stepClock.Elapsed
                });
            }

            totalClock.Stop();
            var evaluated = new AssertionEvaluator().Evaluate(expectedCase, new EvaluationEvidence(stepEvidences));
            return new BaselineExamAttemptResult(evaluated, totalClock.Elapsed);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            totalClock.Stop();
            var reason = ex is OperationCanceledException
                ? "Scenario execution timed out."
                : $"Scenario execution failed: {ex.GetType().Name}.";
            var failed = new AssertionEvaluator().Evaluate(
                expectedCase,
                new EvaluationEvidence(stepEvidences, false, reason));
            return new BaselineExamAttemptResult(failed, totalClock.Elapsed);
        }
    }

    private static ServiceProvider BuildIsolatedServices(string? systemPromptOverride)
    {
        var dbName = $"marktohtml-baseline-exam-{Guid.NewGuid():N}";
        var configValues = new Dictionary<string, string?>
        {
            ["GlobalSettings:" + SettingsMap.EnableEmbeddingBasedSearch] = "False"
        };
        if (!string.IsNullOrWhiteSpace(systemPromptOverride))
        {
            configValues["GlobalSettings:" + SettingsMap.AgentSystemPrompt] = systemPromptOverride;
        }

        var configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(configValues)
            .Build();

        var services = new ServiceCollection();
        services.AddDbContext<InMemoryContext>(options => options.UseInMemoryDatabase(dbName));
        services.AddScoped<TemplateDbContext>(sp => sp.GetRequiredService<InMemoryContext>());
        services.AddMemoryCache();
        services.AddSingleton<IDataProtectionProvider>(new EphemeralDataProtectionProvider());
        services.AddHttpClient();
        services.AddSingleton<IConfiguration>(configuration);
        services.AddLogging();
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
            sp.GetRequiredService<IMemoryCache>(),
            sp.GetRequiredService<IDataProtectionProvider>(),
            NullLogger<GlobalSettingsService>.Instance));

        return services.BuildServiceProvider(new ServiceProviderOptions { ValidateScopes = true });
    }

    private static async Task<AliasMap> SeedScenarioAsync(
        IServiceProvider provider,
        BaselineExamScenario scenario,
        CancellationToken ct)
    {
        var map = new AliasMap();
        using var scope = provider.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<TemplateDbContext>();

        var rolesByName = new Dictionary<string, IdentityRole>(StringComparer.Ordinal);
        foreach (var userSeed in scenario.Setup.Users!)
        {
            var realUserId = $"exam-{userSeed.Id}";
            map.Users[userSeed.Id] = realUserId;
            map.UserAliases[realUserId] = userSeed.Id;
            db.Users.Add(new User
            {
                Id = realUserId,
                UserName = userSeed.Id.Replace('.', '_'),
                NormalizedUserName = userSeed.Id.Replace('.', '_').ToUpperInvariant(),
                Email = $"{userSeed.Id}@exam.invalid",
                NormalizedEmail = $"{userSeed.Id}@exam.invalid".ToUpperInvariant(),
                DisplayName = userSeed.DisplayName
            });

            foreach (var roleName in userSeed.Roles.Where(r => !string.IsNullOrWhiteSpace(r)))
            {
                if (!rolesByName.TryGetValue(roleName, out var role))
                {
                    role = new IdentityRole
                    {
                        Id = $"role-{roleName}",
                        Name = roleName,
                        NormalizedName = roleName.ToUpperInvariant()
                    };
                    rolesByName[roleName] = role;
                    db.Roles.Add(role);
                }

                db.UserRoles.Add(new IdentityUserRole<string>
                {
                    UserId = realUserId,
                    RoleId = role.Id
                });
            }
        }

        var nextFolderId = 1;
        foreach (var folderSeed in scenario.Setup.Folders!)
        {
            var folderId = nextFolderId++;
            map.Folders[folderSeed.Id] = folderId;
            map.FolderAliases[folderId] = folderSeed.Id;
            db.MarkdownDocumentFolders.Add(new MarkdownDocumentFolder
            {
                Id = folderId,
                Name = folderSeed.Name,
                UserId = map.Users[folderSeed.OwnerId],
                ParentFolderId = folderSeed.ParentFolderId != null ? map.Folders[folderSeed.ParentFolderId] : null
            });
        }

        foreach (var docSeed in scenario.Setup.Documents!)
        {
            var docId = Guid.NewGuid();
            map.Documents[docSeed.Id] = docId;
            map.DocumentAliases[docId] = docSeed.Id;
            db.MarkdownDocuments.Add(new MarkdownDocument
            {
                Id = docId,
                Title = docSeed.Title,
                Content = docSeed.Content,
                UserId = map.Users[docSeed.OwnerId],
                FolderId = docSeed.FolderId != null ? map.Folders[docSeed.FolderId] : null,
                IsPublic = docSeed.IsPublic,
                CreationTime = DateTime.UtcNow.AddMinutes(-10),
                UpdatedAt = DateTime.UtcNow.AddMinutes(-5)
            });
        }

        foreach (var shareSeed in scenario.Setup.Shares!)
        {
            var permission = Enum.Parse<SharePermission>(shareSeed.Permission, ignoreCase: false);
            string? roleId = null;
            if (!string.IsNullOrWhiteSpace(shareSeed.RoleName))
            {
                if (!rolesByName.TryGetValue(shareSeed.RoleName, out var role))
                {
                    role = new IdentityRole
                    {
                        Id = $"role-{shareSeed.RoleName}",
                        Name = shareSeed.RoleName,
                        NormalizedName = shareSeed.RoleName.ToUpperInvariant()
                    };
                    rolesByName[shareSeed.RoleName] = role;
                    db.Roles.Add(role);
                }
                roleId = role.Id;
            }

            db.DocumentShares.Add(new DocumentShare
            {
                DocumentId = map.Documents[shareSeed.DocumentId],
                SharedWithUserId = shareSeed.UserId != null ? map.Users[shareSeed.UserId] : null,
                SharedWithRoleId = roleId,
                Permission = permission
            });
        }

        await db.SaveChangesAsync(ct);
        return map;
    }

    private static async Task<AgentConversation> BuildConversationAsync(
        IServiceProvider provider,
        string userId,
        Guid documentId,
        BaselineScenarioStep step,
        CancellationToken ct)
    {
        using var scope = provider.CreateScope();
        var accessService = scope.ServiceProvider.GetRequiredService<DocumentAccessService>();
        var globalSettings = scope.ServiceProvider.GetRequiredService<GlobalSettingsService>();

        var hasDocument = documentId != Guid.Empty;
        string content = string.Empty;
        string? title = null;
        bool canEdit = false;
        bool isPublicOnly = step.IsPublicContextDocument;

        if (hasDocument)
        {
            var access = await accessService.GetAccessLevelAsync(userId, documentId, allowPublicRead: true);
            if (!access.DocumentExists || access.Document == null || access.Level == DocumentAccessLevel.None)
            {
                throw new InvalidOperationException(
                    $"Step user '{step.UserId}' does not have read access to document '{step.DocumentId}'.");
            }

            content = access.Document.Content ?? string.Empty;
            title = access.Document.Title;
            var naturalCanEdit = access.Level is DocumentAccessLevel.Owner or DocumentAccessLevel.Editable;
            canEdit = step.CanEditDocument ?? naturalCanEdit;
            isPublicOnly = step.IsPublicContextDocument || access.IsPublicOnly;
        }

        var systemPrompt = await globalSettings.GetSettingValueAsync(SettingsMap.AgentSystemPrompt);
        systemPrompt = systemPrompt
            .Replace("{documentTitle}", title ?? (hasDocument ? "Untitled Document" : "Workspace"))
            .Replace("{documentContentLength}", content.Length.ToString());

        var conversation = new AgentConversation
        {
            UserId = userId,
            DocumentId = documentId,
            DocumentContent = content,
            DocumentTitle = title,
            CanEditDocument = hasDocument && canEdit,
            IsPublicContextDocument = hasDocument && isPublicOnly,
            Version = 1
        };

        conversation.Messages.Add(new ToolMessagesItem
        {
            Role = "system",
            Content = systemPrompt
        });

        var reminder = !hasDocument
            ? AgentService.WorkspaceOnlySystemReminder
            : conversation.CanEditDocument
                ? AgentService.DocumentSystemReminder
                : AgentService.ReadOnlyDocumentSystemReminder;

        conversation.Messages.Add(new ToolMessagesItem
        {
            Role = "user",
            Content = reminder,
            IsMeta = true
        });

        if (hasDocument)
        {
            conversation.Messages.Add(new ToolMessagesItem
            {
                Role = "user",
                Content = AgentService.BuildDocumentContextBlock(title, documentId, content, conversation.CanEditDocument, isUpdate: false),
                IsMeta = true
            });
            conversation.LastInjectedDocumentHash = AgentService.ComputeContentHash(content);
        }

        conversation.Messages.Add(new ToolMessagesItem
        {
            Role = "user",
            Content = step.UserMessage
        });

        ct.ThrowIfCancellationRequested();
        return conversation;
    }

    private static async Task<JObject> BuildDomainStateSnapshotAsync(
        IServiceProvider provider,
        AliasMap aliases,
        AgentConversation conversation,
        OrderedAgentRunResult runResult,
        int approvedWrites,
        int rejectedWrites,
        CancellationToken ct)
    {
        using var scope = provider.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<TemplateDbContext>();
        var docs = await db.MarkdownDocuments
            .AsNoTracking()
            .OrderBy(d => d.Title)
            .ToListAsync(ct);

        var documentsArray = new JArray();
        JObject? activeDocSnapshot = null;

        foreach (var doc in docs)
        {
            var docAlias = aliases.DocumentAliases.GetValueOrDefault(doc.Id, doc.Id.ToString());
            var ownerAlias = aliases.UserAliases.GetValueOrDefault(doc.UserId, doc.UserId);
            var folderAlias = doc.FolderId.HasValue
                ? aliases.FolderAliases.GetValueOrDefault(doc.FolderId.Value, doc.FolderId.Value.ToString())
                : null;

            var entry = new JObject
            {
                ["id"] = docAlias,
                ["title"] = doc.Title ?? string.Empty,
                ["content"] = doc.Content ?? string.Empty,
                ["ownerId"] = ownerAlias,
                ["folderId"] = folderAlias,
                ["isPublic"] = doc.IsPublic
            };
            documentsArray.Add(entry);

            if (conversation.DocumentId == doc.Id)
            {
                activeDocSnapshot = (JObject)entry.DeepClone();
            }
        }

        var citationsArray = new JArray();
        foreach (var citation in conversation.Citations)
        {
            citationsArray.Add(new JObject
            {
                ["label"] = citation.Label,
                ["documentId"] = aliases.DocumentAliases.GetValueOrDefault(citation.DocumentId, citation.DocumentId.ToString()),
                ["title"] = citation.Title,
                ["accessLabel"] = citation.AccessLabel
            });
        }

        return new JObject
        {
            ["outcome"] = runResult.Outcome.ToString(),
            ["state"] = conversation.State.ToString(),
            ["canEditDocument"] = conversation.CanEditDocument,
            ["pendingAdviceCount"] = conversation.PendingAdviceIds.Count,
            ["approvedWrites"] = approvedWrites,
            ["rejectedWrites"] = rejectedWrites,
            ["activeDocument"] = activeDocSnapshot ?? (JToken)JValue.CreateNull(),
            ["citations"] = citationsArray,
            ["documents"] = documentsArray
        };
    }

    private sealed class AliasMap
    {
        public Dictionary<string, string> Users { get; } = new(StringComparer.Ordinal);
        public Dictionary<string, string> UserAliases { get; } = new(StringComparer.Ordinal);
        public Dictionary<string, int> Folders { get; } = new(StringComparer.Ordinal);
        public Dictionary<int, string> FolderAliases { get; } = new();
        public Dictionary<string, Guid> Documents { get; } = new(StringComparer.Ordinal);
        public Dictionary<Guid, string> DocumentAliases { get; } = new();
    }
}
