using System.Collections.Concurrent;
using System.Text.Json;
using System.Text.RegularExpressions;
using Aiursoft.MarkToHtml.Configuration;
using Aiursoft.MarkToHtml.Entities;
using Aiursoft.MarkToHtml.Services;
using Microsoft.EntityFrameworkCore;
using Microsoft.Playwright;
using static Microsoft.Playwright.Assertions;

namespace Aiursoft.MarkToHtml.Tests.BrowserTests;

[TestClass]
public class AgentAssistantBrowserTests : BrowserTestBase
{
    private readonly List<string> _consoleErrors = [];
    private readonly List<string> _pageErrors = [];

    [TestInitialize]
    public override async Task CreateServer()
    {
        await base.CreateServer();
        _consoleErrors.Clear();
        _pageErrors.Clear();
        Page.Console += (_, msg) =>
        {
            if (msg.Type == "error" && !IsExpectedTestEnvConsoleNoise(msg.Text))
            {
                _consoleErrors.Add(msg.Text);
            }
        };
        Page.Response += (_, resp) =>
        {
            if (resp.Status >= 400 && !IsExpectedTestEnvMissingAsset(resp.Url))
            {
                _consoleErrors.Add($"HTTP {resp.Status} {resp.Request.Method} {resp.Url}");
            }
        };
        Page.PageError += (_, err) => _pageErrors.Add(err);
    }

    [TestMethod]
    public async Task WorkspaceAssistant_LiveSearchCitationsSanitizationHistoryAndMobileLayout()
    {
        var token = $"Orbit{Guid.NewGuid():N}";
        var privateSecret = $"PRIVATE-SECRET-{Guid.NewGuid():N}";
        var synthesisEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseSynthesis = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var callCount = 0;
        var recordedRequests = new ConcurrentQueue<JsonElement>();

        await using var provider = await StartMockClaudeServerAsync(async (body, ct) =>
        {
            recordedRequests.Enqueue(body);
            var step = Interlocked.Increment(ref callCount);
            if (step == 1)
            {
                return Results.Json(new
                {
                    id = "msg-search-1",
                    role = "assistant",
                    stop_reason = "tool_use",
                    content = new object[]
                    {
                        new
                        {
                            type = "tool_use",
                            id = "tool-search-1",
                            name = "SearchAccessibleDocuments",
                            input = new { query = token }
                        }
                    }
                });
            }

            synthesisEntered.TrySetResult();
            await releaseSynthesis.Task.WaitAsync(TimeSpan.FromSeconds(20), ct);

            return Results.Json(new
            {
                id = "msg-search-2",
                role = "assistant",
                stop_reason = "end_turn",
                content = new object[]
                {
                    new
                    {
                        type = "text",
                        text = "Found **critical launch checklist** in [D1].\n\n" +
                               "![tracker](https://evil.example/pixel.png)\n" +
                               "[bad-link](javascript:alert(1))\n" +
                               "[External Reference](https://example.com/docs)"
                    }
                }
            });
        });

        Guid ownDocId;
        try
        {
            using (var scope = Server!.Services.CreateScope())
            {
                var db = scope.ServiceProvider.GetRequiredService<TemplateDbContext>();
                var admin = await db.Users.FirstAsync(u => u.Email == "admin@default.com");
                var otherUser = new User
                {
                    Id = $"other-{Guid.NewGuid():N}",
                    UserName = $"other_{Guid.NewGuid():N}",
                    Email = $"other_{Guid.NewGuid():N}@default.com",
                    DisplayName = "Other User"
                };
                db.Users.Add(otherUser);

                var ownDoc = new MarkdownDocument
                {
                    Id = Guid.NewGuid(),
                    Title = $"{token} Launch Checklist",
                    Content = $"# {token} Checklist\n\nVerify database backups before rollout.",
                    UserId = admin.Id,
                    IsPublic = true
                };
                var otherPrivateDoc = new MarkdownDocument
                {
                    Id = Guid.NewGuid(),
                    Title = $"{token} Private Payroll",
                    Content = $"# Secret\n\n{token} {privateSecret}",
                    UserId = otherUser.Id,
                    IsPublic = false
                };
                db.MarkdownDocuments.AddRange(ownDoc, otherPrivateDoc);
                await db.SaveChangesAsync();
                ownDocId = ownDoc.Id;
            }

            // 1. When Agent is NOT configured, signed-in users must not see the widget
            await ClearAgentConfigAsync();
            await SignInAsAdminAsync();
            await NavigateAsync("/Home/History");
            await Expect(Page.Locator("#doc-assistant-widget")).ToHaveCountAsync(0);

            // 2. Configure Mock Claude API
            await ConfigureAgentAsync($"{provider.Urls.Single()}/v1/messages", "browser-test-claude");

            // 3. Anonymous context must never render widget markup even when Agent is configured
            await using var anonContext = await Page.Context.Browser!.NewContextAsync(new BrowserNewContextOptions
            {
                BaseURL = Http.BaseAddress!.AbsoluteUri
            });
            var anonPage = await anonContext.NewPageAsync();
            var anonHomeResp = await anonPage.GotoAsync($"/share/{ownDocId}");
            Assert.IsNotNull(anonHomeResp);
            Assert.IsTrue(anonHomeResp.Ok);
            await Expect(anonPage.Locator("#doc-assistant-widget")).ToHaveCountAsync(0);
            await anonContext.CloseAsync();

            // 4. Authenticated History page -> workspace mode
            await Page.SetViewportSizeAsync(1280, 820);
            await NavigateAsync("/Home/History");
            var widget = Page.Locator("#doc-assistant-widget");
            await Expect(widget).ToHaveCountAsync(1);
            await Expect(widget).ToHaveAttributeAsync("data-mode", "workspace");
            await Expect(widget).ToHaveAttributeAsync("data-can-edit", "false");

            var fab = Page.Locator("#doc-assistant-toggle");
            await Expect(fab).ToBeVisibleAsync();
            await fab.ClickAsync();
            await Expect(widget).ToHaveClassAsync(new Regex("\\bis-open\\b"));
            await Expect(Page.Locator("#doc-assistant-welcome")).ToBeVisibleAsync();

            // 5. Submit search question & verify live tool activity + matched doc bookmark card
            await Page.Locator("#doc-assistant-input").FillAsync($"Find {token} checklist");
            await Page.Locator("#doc-assistant-send").ClickAsync();

            await Expect(Page.Locator(".doc-msg-user")).ToContainTextAsync($"Find {token} checklist");
            await synthesisEntered.Task.WaitAsync(TimeSpan.FromSeconds(15));

            var liveStage = Page.Locator("#doc-assistant-live");
            await Expect(liveStage).ToBeVisibleAsync(new() { Timeout = 10_000 });
            await Expect(liveStage.Locator(".doc-timeline-step").First).ToContainTextAsync(token);
            await Expect(liveStage.Locator(".doc-live-doc-card").First).ToContainTextAsync($"{token} Launch Checklist");

            // 6. Release synthesis and assert rendered Markdown, inline [D1] citation, sources, trail & HTML sanitization
            releaseSynthesis.TrySetResult();

            var assistantMsg = Page.Locator(".doc-msg-assistant");
            await Expect(assistantMsg).ToBeVisibleAsync(new() { Timeout = 10_000 });
            await Expect(assistantMsg.Locator(".doc-assistant-markdown strong").First).ToHaveTextAsync("critical launch checklist");
            await Expect(assistantMsg.Locator(".doc-inline-citation")).ToHaveTextAsync("D1");
            await assistantMsg.Locator(".doc-inline-citation").HoverAsync();
            var citationPopover = Page.Locator(".doc-citation-popover");
            await Expect(citationPopover).ToBeVisibleAsync();
            await Expect(citationPopover.Locator(".doc-citation-popover-title")).ToContainTextAsync($"{token} Launch Checklist");
            await Expect(assistantMsg.Locator(".doc-source-chip")).ToContainTextAsync($"{token} Launch Checklist");
            await Expect(assistantMsg.Locator(".doc-trail-summary")).ToContainTextAsync("Search activity");
            await Expect(assistantMsg.Locator(".doc-trail-details")).Not.ToHaveAttributeAsync("open", "");
            await assistantMsg.Locator(".doc-trail-summary").ClickAsync();
            await Expect(assistantMsg.Locator(".doc-trail-details .doc-timeline-step.is-done").First).ToContainTextAsync(token);
            await assistantMsg.Locator(".doc-trail-summary").ClickAsync();

            // HTML sanitization checks on rendered assistant output
            await Expect(assistantMsg.Locator("img")).ToHaveCountAsync(0);
            await Expect(assistantMsg.Locator("a[href^='javascript:' i]")).ToHaveCountAsync(0);
            var badLink = assistantMsg.Locator("a", new() { HasTextString = "bad-link" });
            if (await badLink.CountAsync() > 0)
            {
                Assert.IsNull(await badLink.First.GetAttributeAsync("href"),
                    "javascript: href must be stripped from assistant output.");
            }
            var extLink = assistantMsg.Locator("a", new() { HasTextString = "External Reference" });
            await Expect(extLink).ToHaveAttributeAsync("target", "_blank");
            await Expect(extLink).ToHaveAttributeAsync("rel", "noopener noreferrer nofollow");

            // Security check: private doc of another user was never sent to the LLM
            var allRequestsJson = string.Join("\n", recordedRequests.Select(r => r.GetRawText()));
            StringAssert.Contains(allRequestsJson, $"{token} Launch Checklist");
            Assert.IsFalse(allRequestsJson.Contains(privateSecret, StringComparison.Ordinal),
                "Another user's private document content leaked into workspace tool output.");

            // 7. History popover: new conversation -> switch back -> delete
            await Page.Locator("#doc-assistant-new").ClickAsync();
            await Expect(Page.Locator("#doc-assistant-welcome")).ToBeVisibleAsync();
            await Expect(Page.Locator("#doc-assistant-history-badge")).ToHaveTextAsync("1");

            await Page.Locator("#doc-assistant-history-btn").ClickAsync();
            var historyPopover = Page.Locator("#doc-assistant-history-popover");
            await Expect(historyPopover).ToBeVisibleAsync();
            await Expect(historyPopover.Locator(".doc-assistant-history-title").First).ToContainTextAsync($"Find {token} checklist");
            await historyPopover.Locator(".doc-assistant-history-select").First.ClickAsync();

            await Expect(historyPopover).ToBeHiddenAsync();
            await Expect(Page.Locator(".doc-msg-assistant .doc-inline-citation")).ToHaveTextAsync("D1");

            await Page.Locator("#doc-assistant-history-btn").ClickAsync();
            await historyPopover.Locator(".doc-assistant-history-delete").First.ClickAsync();
            await Expect(Page.Locator("#doc-assistant-welcome")).ToBeVisibleAsync();

            // 8. Mobile viewport geometry & zero horizontal overflow
            await Page.SetViewportSizeAsync(390, 844);
            var hasHorizontalOverflow = await Page.EvaluateAsync<bool>(
                "() => document.documentElement.scrollWidth > window.innerWidth");
            Assert.IsFalse(hasHorizontalOverflow, "Mobile assistant panel must not cause horizontal overflow.");

            // 9. Navigating to shared read-only view switches widget to readonly-doc mode
            await NavigateAsync($"/share/{ownDocId}");
            await Expect(Page.Locator("#doc-assistant-widget")).ToHaveAttributeAsync("data-mode", "readonly-doc");
            await Expect(Page.Locator("#doc-assistant-widget")).ToHaveAttributeAsync("data-can-edit", "false");

            AssertNoBrowserErrors();
        }
        finally
        {
            releaseSynthesis.TrySetResult();
            await ClearAgentConfigAsync();
        }
    }

    [TestMethod]
    public async Task EditorAssistant_ApprovePreservesConcurrentManualEditAndRejectFollowUpWorks()
    {
        var callCount = 0;
        var recordedRequests = new ConcurrentQueue<JsonElement>();

        await using var provider = await StartMockClaudeServerAsync((body, _) =>
        {
            recordedRequests.Enqueue(body);
            var step = Interlocked.Increment(ref callCount);
            return Task.FromResult(step switch
            {
                1 => Results.Json(new
                {
                    id = "msg-edit-1",
                    role = "assistant",
                    stop_reason = "tool_use",
                    content = new object[]
                    {
                        new { type = "text", text = "I will update the footer." },
                        new
                        {
                            type = "tool_use",
                            id = "edit-footer-1",
                            name = "ReplaceText",
                            input = new { oldString = "Footer original", newString = "Footer updated by AI" }
                        }
                    }
                }),
                2 => Results.Json(new
                {
                    id = "msg-edit-2",
                    role = "assistant",
                    stop_reason = "end_turn",
                    content = new object[]
                    {
                        new { type = "text", text = "Footer edit applied successfully." }
                    }
                }),
                3 => Results.Json(new
                {
                    id = "msg-edit-3",
                    role = "assistant",
                    stop_reason = "tool_use",
                    content = new object[]
                    {
                        new { type = "text", text = "I also suggest changing the middle section." },
                        new
                        {
                            type = "tool_use",
                            id = "edit-middle-2",
                            name = "ReplaceText",
                            input = new { oldString = "Middle section", newString = "Middle rewritten by AI" }
                        }
                    }
                }),
                _ => Results.Json(new
                {
                    id = "msg-edit-4",
                    role = "assistant",
                    stop_reason = "end_turn",
                    content = new object[]
                    {
                        new { type = "text", text = "Understood, I kept the middle section unchanged." }
                    }
                })
            });
        });

        try
        {
            var docId = await SeedAdminDocumentAsync(
                "Concurrent Edit Doc",
                "Intro original\n\nMiddle section\n\nFooter original");
            await ConfigureAgentAsync($"{provider.Urls.Single()}/v1/messages", "browser-test-claude");

            await SignInAsAdminAsync();
            await Page.SetViewportSizeAsync(1280, 820);
            await NavigateAsync($"/Home/Edit/{docId}");
            await WaitForEditorReadyAsync();

            var widget = Page.Locator("#doc-assistant-widget");
            await Expect(widget).ToHaveAttributeAsync("data-mode", "edit");
            await Expect(widget).ToHaveAttributeAsync("data-can-edit", "true");

            // 1. Propose edit -> verify diff card renders and document is untouched before approval
            await Page.Locator("#doc-assistant-toggle").ClickAsync();
            await Page.Locator("#doc-assistant-input").FillAsync("Update the footer");
            await Page.Locator("#doc-assistant-send").ClickAsync();

            var adviceCard = Page.Locator(".doc-advice-card");
            await Expect(adviceCard).ToBeVisibleAsync(new() { Timeout = 10_000 });
            await Expect(adviceCard.Locator(".doc-diff-remove")).ToContainTextAsync("Footer original");
            await Expect(adviceCard.Locator(".doc-diff-add")).ToContainTextAsync("Footer updated by AI");

            Assert.AreEqual("Intro original\n\nMiddle section\n\nFooter original", await GetEditorValueAsync());

            // 2. Simulate concurrent manual user edit in Monaco before approving AI proposal
            await SetEditorValueAsync("Intro edited by user\n\nMiddle section\n\nFooter original");

            // 3. Approve & Apply -> verify both manual edit and AI edit are preserved in Monaco, preview, and DB
            await adviceCard.Locator(".doc-advice-btn-approve").ClickAsync();

            await Expect(Page.Locator(".doc-msg-assistant").Last).ToContainTextAsync("Footer edit applied successfully.", new() { Timeout = 10_000 });
            await Expect(Page.Locator(".doc-advice-card")).ToHaveCountAsync(0);
            await Expect(Page.Locator("#doc-assistant-status")).ToHaveClassAsync(new Regex("\\bis-success\\b"));

            const string expectedMerged = "Intro edited by user\n\nMiddle section\n\nFooter updated by AI";
            Assert.AreEqual(expectedMerged, await GetEditorValueAsync());
            await Expect(Page.Locator("#printable-area")).ToContainTextAsync("Intro edited by user");
            await Expect(Page.Locator("#printable-area")).ToContainTextAsync("Footer updated by AI");

            // Verify persisted cleanly to database
            using (var scope = Server!.Services.CreateScope())
            {
                var db = scope.ServiceProvider.GetRequiredService<TemplateDbContext>();
                var persisted = await db.MarkdownDocuments.AsNoTracking().SingleAsync(d => d.Id == docId);
                Assert.AreEqual(expectedMerged, persisted.Content);
            }

            // 4. Continuation in the same conversation -> propose second edit -> Reject
            await Page.Locator("#doc-assistant-input").FillAsync("Rewrite middle too");
            await Page.Locator("#doc-assistant-send").ClickAsync();

            var secondCard = Page.Locator(".doc-advice-card");
            await Expect(secondCard).ToBeVisibleAsync(new() { Timeout = 10_000 });
            await secondCard.Locator(".doc-advice-btn-reject").ClickAsync();

            await Expect(Page.Locator(".doc-msg-assistant").Last)
                .ToContainTextAsync("Understood, I kept the middle section unchanged.", new() { Timeout = 10_000 });
            await Expect(Page.Locator(".doc-advice-card")).ToHaveCountAsync(0);
            Assert.AreEqual(expectedMerged, await GetEditorValueAsync());

            // Verify model received REJECTED tool feedback
            var finalReqJson = recordedRequests.Last().GetRawText();
            StringAssert.Contains(finalReqJson, "REJECTED:");

            // 5. Reloading the page should load persisted content without triggering an unsaved beforeunload block
            await Page.ReloadAsync();
            await WaitForEditorReadyAsync();
            Assert.AreEqual(expectedMerged, await GetEditorValueAsync());

            AssertNoBrowserErrors();
        }
        finally
        {
            await ClearAgentConfigAsync();
        }
    }

    [TestMethod]
    public async Task EditorAssistant_RapidMultiAdviceApprovalAppliesBothEditsWithoutClobbering()
    {
        var callCount = 0;

        await using var provider = await StartMockClaudeServerAsync((_, _) =>
        {
            var step = Interlocked.Increment(ref callCount);
            return Task.FromResult(step == 1
                ? Results.Json(new
                {
                    id = "msg-multi-1",
                    role = "assistant",
                    stop_reason = "tool_use",
                    content = new object[]
                    {
                        new { type = "text", text = "I propose two focused edits." },
                        new
                        {
                            type = "tool_use",
                            id = "multi-1",
                            name = "ReplaceText",
                            input = new { oldString = "Timeout: 30s", newString = "Timeout: 10s" }
                        },
                        new
                        {
                            type = "tool_use",
                            id = "multi-2",
                            name = "ReplaceText",
                            input = new { oldString = "Alerts: email only", newString = "Alerts: AlertCenter" }
                        }
                    }
                })
                : Results.Json(new
                {
                    id = "msg-multi-2",
                    role = "assistant",
                    stop_reason = "end_turn",
                    content = new object[]
                    {
                        new { type = "text", text = "Both deploy guide edits are applied." }
                    }
                }));
        });

        try
        {
            const string initialContent = "# Deploy Guide\n\nTimeout: 30s\n\nAlerts: email only";
            var docId = await SeedAdminDocumentAsync("Deploy Guide", initialContent);
            await ConfigureAgentAsync($"{provider.Urls.Single()}/v1/messages", "browser-test-claude");

            await SignInAsAdminAsync();
            await Page.SetViewportSizeAsync(1280, 820);
            await NavigateAsync($"/Home/Edit/{docId}");
            await WaitForEditorReadyAsync();

            await Page.Locator("#doc-assistant-toggle").ClickAsync();
            await Page.Locator("#doc-assistant-input").FillAsync("Update timeout and alerts");
            await Page.Locator("#doc-assistant-send").ClickAsync();

            var cards = Page.Locator(".doc-advice-card");
            await Expect(cards).ToHaveCountAsync(2, new() { Timeout = 10_000 });
            var firstAdviceId = await cards.Nth(0).GetAttributeAsync("data-advice-id");
            var secondAdviceId = await cards.Nth(1).GetAttributeAsync("data-advice-id");
            Assert.IsFalse(string.IsNullOrWhiteSpace(firstAdviceId));
            Assert.IsFalse(string.IsNullOrWhiteSpace(secondAdviceId));

            // Approve both cards back-to-back by stable advice ID without waiting for the first edit to update Monaco
            await Page.Locator($".doc-advice-card[data-advice-id='{firstAdviceId}'] .doc-advice-btn-approve").ClickAsync();
            await Page.Locator($".doc-advice-card[data-advice-id='{secondAdviceId}'] .doc-advice-btn-approve").ClickAsync();

            await Expect(Page.Locator(".doc-msg-assistant").Last)
                .ToContainTextAsync("Both deploy guide edits are applied.", new() { Timeout = 15_000 });
            await Expect(Page.Locator(".doc-advice-card")).ToHaveCountAsync(0);

            var editorContent = await GetEditorValueAsync();
            StringAssert.Contains(editorContent, "Timeout: 10s");
            StringAssert.Contains(editorContent, "Alerts: AlertCenter");

            using (var scope = Server!.Services.CreateScope())
            {
                var db = scope.ServiceProvider.GetRequiredService<TemplateDbContext>();
                var persisted = await db.MarkdownDocuments.AsNoTracking().SingleAsync(d => d.Id == docId);
                StringAssert.Contains(persisted.Content!, "Timeout: 10s");
                StringAssert.Contains(persisted.Content!, "Alerts: AlertCenter");
            }

            Assert.AreEqual(2, callCount, "Model must be resumed exactly once after both approvals finish.");
            AssertNoBrowserErrors();
        }
        finally
        {
            await ClearAgentConfigAsync();
        }
    }

    [TestMethod]
    public async Task WorkspaceAssistant_StopMidGenerationAndContinueConversationCleanly()
    {
        var firstCallEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var callCount = 0;

        await using var provider = await StartMockClaudeServerAsync(async (_, ct) =>
        {
            var step = Interlocked.Increment(ref callCount);
            if (step == 1)
            {
                firstCallEntered.TrySetResult();
                // Wait until cancelled by StopTurn or safety timeout
                await Task.Delay(TimeSpan.FromSeconds(20), ct);
            }

            return Results.Json(new
            {
                id = $"msg-stop-{step}",
                role = "assistant",
                stop_reason = "end_turn",
                content = new object[]
                {
                    new { type = "text", text = "Recovered cleanly after stop." }
                }
            });
        });

        try
        {
            await ConfigureAgentAsync($"{provider.Urls.Single()}/v1/messages", "browser-test-claude");
            await SignInAsAdminAsync();
            await Page.SetViewportSizeAsync(1280, 820);
            await NavigateAsync("/Home/History");

            await Page.Locator("#doc-assistant-toggle").ClickAsync();
            await Page.Locator("#doc-assistant-input").FillAsync("First slow request");
            await Page.Locator("#doc-assistant-send").ClickAsync();

            await firstCallEntered.Task.WaitAsync(TimeSpan.FromSeconds(10));
            var stopBtn = Page.Locator("#doc-assistant-cancel");
            await Expect(stopBtn).ToBeVisibleAsync();

            // Click Stop while model call is in flight
            await stopBtn.ClickAsync();

            // UI must transition to Cancelled cleanly (not Error!) and re-enable composer
            await Expect(Page.Locator("#doc-assistant-status")).ToContainTextAsync("Stopped generating.", new() { Timeout = 10_000 });
            await Expect(stopBtn).ToBeHiddenAsync();
            await Expect(Page.Locator("#doc-assistant-send")).ToBeVisibleAsync();

            // Continuing in the SAME conversation after Stop must succeed cleanly
            await Page.Locator("#doc-assistant-input").FillAsync("Follow-up after stopping");
            await Page.Locator("#doc-assistant-send").ClickAsync();

            await Expect(Page.Locator(".doc-msg-assistant").Last)
                .ToContainTextAsync("Recovered cleanly after stop.", new() { Timeout = 10_000 });

            AssertNoBrowserErrors();
        }
        finally
        {
            await ClearAgentConfigAsync();
        }
    }

    [TestMethod]
    public async Task EditorAssistant_ApprovalConflictPreservesUserEditAndRecoversCleanly()
    {
        var callCount = 0;
        var recordedRequests = new ConcurrentQueue<JsonElement>();

        await using var provider = await StartMockClaudeServerAsync((body, _) =>
        {
            recordedRequests.Enqueue(body);
            var step = Interlocked.Increment(ref callCount);
            return Task.FromResult(step == 1
                ? Results.Json(new
                {
                    id = "msg-conflict-1",
                    role = "assistant",
                    stop_reason = "tool_use",
                    content = new object[]
                    {
                        new { type = "text", text = "Proposing a replacement." },
                        new
                        {
                            type = "tool_use",
                            id = "conflict-1",
                            name = "ReplaceText",
                            input = new { oldString = "Target paragraph", newString = "AI replacement" }
                        }
                    }
                })
                : Results.Json(new
                {
                    id = "msg-conflict-2",
                    role = "assistant",
                    stop_reason = "end_turn",
                    content = new object[]
                    {
                        new { type = "text", text = "Detected your manual changes and kept them intact." }
                    }
                }));
        });

        try
        {
            const string originalContent = "# Title\n\nTarget paragraph\n\nEnd";
            var docId = await SeedAdminDocumentAsync("Conflict Test Doc", originalContent);
            await ConfigureAgentAsync($"{provider.Urls.Single()}/v1/messages", "browser-test-claude");

            await SignInAsAdminAsync();
            await Page.SetViewportSizeAsync(1280, 820);
            await NavigateAsync($"/Home/Edit/{docId}");
            await WaitForEditorReadyAsync();

            await Page.Locator("#doc-assistant-toggle").ClickAsync();
            await Page.Locator("#doc-assistant-input").FillAsync("Rewrite target paragraph");
            await Page.Locator("#doc-assistant-send").ClickAsync();

            var card = Page.Locator(".doc-advice-card");
            await Expect(card).ToBeVisibleAsync(new() { Timeout = 10_000 });

            // User directly overwrites the exact target text before clicking Approve
            const string manualRewrite = "# Title\n\nUser rewrote target manually\n\nEnd";
            await SetEditorValueAsync(manualRewrite);

            await card.Locator(".doc-advice-btn-approve").ClickAsync();

            await Expect(Page.Locator(".doc-msg-assistant").Last)
                .ToContainTextAsync("Detected your manual changes and kept them intact.", new() { Timeout = 10_000 });
            await Expect(Page.Locator(".doc-advice-card")).ToHaveCountAsync(0);

            // Editor must preserve the user's manual rewrite; DB must not have been overwritten with AI text
            Assert.AreEqual(manualRewrite, await GetEditorValueAsync());
            using (var scope = Server!.Services.CreateScope())
            {
                var db = scope.ServiceProvider.GetRequiredService<TemplateDbContext>();
                var persisted = await db.MarkdownDocuments.AsNoTracking().SingleAsync(d => d.Id == docId);
                Assert.AreEqual(originalContent, persisted.Content);
            }

            var secondReqJson = recordedRequests.Last().GetRawText();
            StringAssert.Contains(secondReqJson, "Conflict:");

            AssertNoBrowserErrors();
        }
        finally
        {
            await ClearAgentConfigAsync();
        }
    }

    [TestMethod]
    public async Task EditorAssistant_ResumesInFlightTurnAcrossReloadAndSynthesizesAtMaxSteps()
    {
        var ninthToolDone = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseFinalSynthesis = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var callCount = 0;
        var recordedRequests = new ConcurrentQueue<JsonElement>();

        await using var provider = await StartMockClaudeServerAsync(async (body, ct) =>
        {
            recordedRequests.Enqueue(body);
            var step = Interlocked.Increment(ref callCount);
            if (step <= 9)
            {
                return Results.Json(new
                {
                    id = $"msg-loop-{step}",
                    role = "assistant",
                    stop_reason = "tool_use",
                    content = new object[]
                    {
                        new
                        {
                            type = "tool_use",
                            id = $"read-{step}",
                            name = "ReadFullDocument",
                            input = new { }
                        }
                    }
                });
            }

            ninthToolDone.TrySetResult();
            await releaseFinalSynthesis.Task.WaitAsync(TimeSpan.FromSeconds(20), ct);

            return Results.Json(new
            {
                id = "msg-loop-10",
                role = "assistant",
                stop_reason = "end_turn",
                content = new object[]
                {
                    new { type = "text", text = "Synthesized final summary on step ten." }
                }
            });
        });

        try
        {
            var docId = await SeedAdminDocumentAsync("Reload Synthesis Doc", "# Chapter 1\n\nDetailed notes.");
            await ConfigureAgentAsync($"{provider.Urls.Single()}/v1/messages", "browser-test-claude");

            await SignInAsAdminAsync();
            await Page.SetViewportSizeAsync(1280, 820);
            await NavigateAsync($"/Home/Edit/{docId}");
            await WaitForEditorReadyAsync();

            await Page.Locator("#doc-assistant-toggle").ClickAsync();
            await Page.Locator("#doc-assistant-input").FillAsync("Analyze all sections thoroughly");
            await Page.Locator("#doc-assistant-send").ClickAsync();

            await ninthToolDone.Task.WaitAsync(TimeSpan.FromSeconds(15));

            // Reload the editor page while the 10th synthesis request is still in flight
            await Page.ReloadAsync();
            await WaitForEditorReadyAsync();

            // Panel must restore open state and automatically resume polling the in-flight conversation
            await Expect(Page.Locator("#doc-assistant-widget")).ToHaveClassAsync(new Regex("\\bis-open\\b"));
            await Expect(Page.Locator("#doc-assistant-live")).ToBeVisibleAsync(new() { Timeout = 10_000 });

            releaseFinalSynthesis.TrySetResult();

            var assistantMsg = Page.Locator(".doc-msg-assistant").Last;
            await Expect(assistantMsg).ToContainTextAsync("Synthesized final summary on step ten.", new() { Timeout = 10_000 });
            await Expect(assistantMsg.Locator(".doc-trail-summary")).ToContainTextAsync("Search activity (9)");

            // Verify the 10th request omitted tools (forced tool-less final synthesis)
            var requests = recordedRequests.ToArray();
            Assert.AreEqual(10, requests.Length);
            Assert.IsTrue(requests[8].TryGetProperty("tools", out _), "9th request should still provide tools.");
            Assert.IsFalse(requests[9].TryGetProperty("tools", out _), "10th request must omit tools for final synthesis.");

            AssertNoBrowserErrors();
        }
        finally
        {
            releaseFinalSynthesis.TrySetResult();
            await ClearAgentConfigAsync();
        }
    }

    private static async Task<WebApplication> StartMockClaudeServerAsync(
        Func<JsonElement, CancellationToken, Task<IResult>> handler)
    {
        var builder = WebApplication.CreateSlimBuilder();
        builder.WebHost.UseUrls("http://127.0.0.1:0");
        var app = builder.Build();
        app.MapPost("/v1/messages", async (HttpRequest request, CancellationToken ct) =>
        {
            using var doc = await JsonDocument.ParseAsync(request.Body, cancellationToken: ct);
            return await handler(doc.RootElement.Clone(), ct);
        });
        await app.StartAsync();
        return app;
    }

    private async Task ConfigureAgentAsync(string endpoint, string model)
    {
        using var scope = Server!.Services.CreateScope();
        var settings = scope.ServiceProvider.GetRequiredService<GlobalSettingsService>();
        await settings.UpdateSettingAsync(SettingsMap.AgentApiEndpoint, endpoint);
        await settings.UpdateSettingAsync(SettingsMap.AgentApiModel, model);
        await settings.UpdateSettingAsync(SettingsMap.AgentApiToken, "test-token");
        await settings.UpdateSettingAsync(SettingsMap.EnableEmbeddingBasedSearch, "False");
    }

    private async Task ClearAgentConfigAsync()
    {
        using var scope = Server!.Services.CreateScope();
        var settings = scope.ServiceProvider.GetRequiredService<GlobalSettingsService>();
        await settings.UpdateSettingAsync(SettingsMap.AgentApiEndpoint, string.Empty);
        await settings.UpdateSettingAsync(SettingsMap.AgentApiModel, string.Empty);
        await settings.UpdateSettingAsync(SettingsMap.AgentApiToken, string.Empty);
    }

    private async Task<Guid> SeedAdminDocumentAsync(string title, string content)
    {
        using var scope = Server!.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<TemplateDbContext>();
        var admin = await db.Users.FirstAsync(u => u.Email == "admin@default.com");
        var doc = new MarkdownDocument
        {
            Id = Guid.NewGuid(),
            Title = title,
            Content = content,
            UserId = admin.Id,
            IsPublic = false
        };
        db.MarkdownDocuments.Add(doc);
        await db.SaveChangesAsync();
        return doc.Id;
    }

    private async Task SignInAsAdminAsync()
    {
        await NavigateAsync("/Manage/Index");
        await Expect(Page).ToHaveURLAsync(new Regex("/Account/Login\\?", RegexOptions.IgnoreCase));

        var form = Page.Locator("form").Filter(new() { Has = Page.Locator("#EmailOrUserName") });
        await form.Locator("#EmailOrUserName").FillAsync("admin@default.com");
        await form.Locator("#Password").FillAsync("Admin@123456!");
        await form.Locator("button[type=submit]").ClickAsync();
        await Expect(Page).ToHaveURLAsync(new Regex("/Manage/Index(?:\\?.*)?$", RegexOptions.IgnoreCase));
    }

    private async Task NavigateAsync(string path)
    {
        var response = await Page.GotoAsync(path);
        Assert.IsNotNull(response);
        Assert.IsTrue(response.Ok, $"{path}: HTTP {response.Status}");
    }

    private async Task WaitForEditorReadyAsync()
    {
        await Expect(Page.Locator("#markdown-editor-container .monaco-editor")).ToBeVisibleAsync(new() { Timeout = 15_000 });
        await Page.WaitForFunctionAsync("() => window.monaco && window.monaco.editor.getModels().length > 0");
    }

    private Task<string> GetEditorValueAsync() =>
        Page.EvaluateAsync<string>("() => window.monaco.editor.getModels()[0].getValue()");

    private Task SetEditorValueAsync(string content) =>
        Page.EvaluateAsync("value => window.monaco.editor.getModels()[0].setValue(value)", content);

    private static bool IsExpectedTestEnvConsoleNoise(string message) =>
        message.StartsWith("Failed to load resource: the server responded with a status of 404", StringComparison.Ordinal);

    private static bool IsExpectedTestEnvMissingAsset(string url)
    {
        if (!Uri.TryCreate(url, UriKind.Absolute, out var uri)) return false;
        return uri.AbsolutePath is "/logo.svg" or "/favicon.svg" ||
               uri.AbsolutePath.StartsWith("/download/avatar/", StringComparison.Ordinal);
    }

    private void AssertNoBrowserErrors()
    {
        Assert.AreEqual(0, _pageErrors.Count, $"Unhandled page errors: {string.Join(" | ", _pageErrors)}");
        Assert.AreEqual(0, _consoleErrors.Count, $"Console errors: {string.Join(" | ", _consoleErrors)}");
    }
}
