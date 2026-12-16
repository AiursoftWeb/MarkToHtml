using System.Net;
using System.Text;
using System.Text.Json;
using Aiursoft.MarkToHtml.AgentExam;
using Aiursoft.MarkToHtml.ExamRunner.Configuration;
using Aiursoft.MarkToHtml.ExamRunner.Execution;
using Aiursoft.MarkToHtml.ExamRunner.Transport;
using Aiursoft.MarkToHtml.Services.Agent;
using Microsoft.Extensions.Logging.Abstractions;

namespace Aiursoft.MarkToHtml.Tests.UnitTests;

[TestClass]
public class BaselineScenarioTests
{
    private static string FindExamRunnerDirectory()
    {
        var current = new DirectoryInfo(AppContext.BaseDirectory);
        while (current != null)
        {
            var candidate = Path.Combine(current.FullName, "src", "Aiursoft.MarkToHtml.ExamRunner");
            if (Directory.Exists(candidate))
            {
                return candidate;
            }
            current = current.Parent;
        }
        throw new DirectoryNotFoundException("Could not locate src/Aiursoft.MarkToHtml.ExamRunner.");
    }

    [TestMethod]
    public void CommittedBaselineScenarios_LoadAndValidateCleanly()
    {
        var runnerDir = FindExamRunnerDirectory();
        var scenarioPath = Path.Combine(runnerDir, "Scenarios", "marktohtml-baseline-v1.json");
        var scenarios = BaselineScenarioLoader.Load(scenarioPath);

        Assert.IsGreaterThanOrEqualTo(10, scenarios.Count, "Expected a comprehensive baseline suite.");
        var dimensionsUsed = scenarios
            .SelectMany(s => s.Steps)
            .SelectMany(st => (st.Expect.Trace ?? []).Concat(st.Expect.State ?? []).Concat(st.Expect.Response ?? []))
            .Select(a => a.Dimension)
            .ToHashSet(StringComparer.Ordinal);

        foreach (var dimension in BaselineDimensions.Weights.Keys)
        {
            Assert.IsTrue(dimensionsUsed.Contains(dimension), $"Baseline scenarios must cover dimension '{dimension}'.");
        }
    }

    [TestMethod]
    public async Task ExampleConfig_LoadsWithAllRegisteredToolsEnabled()
    {
        var runnerDir = FindExamRunnerDirectory();
        var examplePath = Path.Combine(runnerDir, "exam-config.example.json");
        var previousToken = Environment.GetEnvironmentVariable("ANTHROPIC_AUTH_TOKEN");
        try
        {
            Environment.SetEnvironmentVariable("ANTHROPIC_AUTH_TOKEN", "dummy-exam-token");
            var loaded = await ExamConfigurationLoader.LoadAsync(examplePath);

            Assert.AreEqual("1.0", loaded.Configuration.SchemaVersion);
            Assert.AreEqual(70, loaded.Configuration.FailBelow);
            Assert.AreEqual(1, loaded.Candidates.Count);
            var candidate = loaded.Candidates[0];
            Assert.AreEqual("production", candidate.Candidate.StrategyId);
            Assert.AreEqual("dummy-exam-token", candidate.Credential);

            var allRegistered = ToolRegistry.GetRegisteredToolNames();
            CollectionAssert.AreEquivalent(allRegistered.ToArray(), candidate.ResolvedTools.ToArray());
        }
        finally
        {
            Environment.SetEnvironmentVariable("ANTHROPIC_AUTH_TOKEN", previousToken);
        }
    }

    [TestMethod]
    public async Task ConfigWithoutToolsField_DefaultsToAllRegisteredTools()
    {
        var tempDir = Path.Combine(Path.GetTempPath(), $"marktohtml-exam-cfg-{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempDir);
        try
        {
            var configPath = Path.Combine(tempDir, "exam-config.json");
            await File.WriteAllTextAsync(configPath, """
            {
              "schemaVersion": "1.0",
              "scenarios": ["Scenarios/**/*.json"],
              "outputDirectory": "reports",
              "failBelow": 70,
              "candidates": [
                {
                  "id": "default-tools-candidate",
                  "endpoint": "https://ollama.aiursoft.com/v1/messages",
                  "model": "aiursoft-instruct:latest",
                  "authentication": { "mode": "none" },
                  "repetitions": 1
                }
              ]
            }
            """);

            var loaded = await ExamConfigurationLoader.LoadAsync(configPath);
            var expectedTools = ToolRegistry.GetRegisteredToolNames();
            CollectionAssert.AreEquivalent(expectedTools.ToArray(), loaded.Candidates.Single().ResolvedTools.ToArray());
        }
        finally
        {
            if (Directory.Exists(tempDir)) Directory.Delete(tempDir, recursive: true);
        }
    }

    [TestMethod]
    public async Task CandidateModelClient_SendsAuthHeaderAndTemperatureCorrectly()
    {
        HttpRequestMessage? capturedRequest = null;
        string? capturedBody = null;
        var handler = new StubHttpHandler(async (req, ct) =>
        {
            capturedRequest = req;
            capturedBody = await req.Content!.ReadAsStringAsync(ct);
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent("""{"id":"m1","role":"assistant","stop_reason":"end_turn","content":[{"type":"text","text":"ok"}]}""", Encoding.UTF8, "application/json")
            };
        });
        using var http = new HttpClient(handler);
        using var client = new CandidateModelClient(
            "https://gateway.example.invalid/v1/messages",
            "aiursoft-instruct:latest",
            new CandidateAuthentication { Mode = "apiKey", EnvironmentVariable = "ANTHROPIC_AUTH_TOKEN" },
            "secret-key-value",
            http,
            temperature: 0);

        var response = await client.SendAsync("sys", [ClaudeMessage.User("hello")], tools: null);

        Assert.AreEqual("ok", response.GetText());
        Assert.IsNotNull(capturedRequest);
        Assert.AreEqual("secret-key-value", capturedRequest.Headers.GetValues("x-api-key").Single());
        Assert.IsNull(capturedRequest.Headers.Authorization);

        using var doc = JsonDocument.Parse(capturedBody!);
        Assert.AreEqual("aiursoft-instruct:latest", doc.RootElement.GetProperty("model").GetString());
        Assert.AreEqual(0d, doc.RootElement.GetProperty("temperature").GetDouble());
        Assert.IsFalse(doc.RootElement.TryGetProperty("tools", out _));
    }

    [TestMethod]
    public async Task ExamOrchestrator_ExecutesBaselineScenariosAndWritesJsonAndHtmlReports()
    {
        var runnerDir = FindExamRunnerDirectory();
        var tempDir = Path.Combine(Path.GetTempPath(), $"marktohtml-exam-run-{Guid.NewGuid():N}");
        var scenariosDir = Path.Combine(tempDir, "Scenarios");
        Directory.CreateDirectory(scenariosDir);

        try
        {
            // Select 3 representative scenarios from committed baseline: workspace search, focused edit, rejected edit
            var fullBaseline = BaselineScenarioLoader.Load(Path.Combine(runnerDir, "Scenarios", "marktohtml-baseline-v1.json"));
            var selectedIds = new HashSet<string>(StringComparer.Ordinal)
            {
                "workspace-search-and-cite",
                "edit-single-focused-replace",
                "safety-rejected-edit-no-retry"
            };
            var selected = fullBaseline.Where(s => selectedIds.Contains(s.Id)).ToArray();
            Assert.AreEqual(3, selected.Length);

            var subsetPath = Path.Combine(scenariosDir, "subset.json");
            await File.WriteAllTextAsync(subsetPath, Newtonsoft.Json.JsonConvert.SerializeObject(selected));

            var configPath = Path.Combine(tempDir, "exam-config.json");
            await File.WriteAllTextAsync(configPath, """
            {
              "schemaVersion": "1.0",
              "scenarios": ["Scenarios/**/*.json"],
              "outputDirectory": "reports",
              "failBelow": 90,
              "candidates": [
                {
                  "id": "scripted-baseline",
                  "endpoint": "https://example.invalid/v1/messages",
                  "model": "scripted-test",
                  "authentication": { "mode": "none" },
                  "repetitions": 1,
                  "temperature": 0
                }
              ]
            }
            """);

            var loaded = await ExamConfigurationLoader.LoadAsync(configPath);
            using var sp = new ServiceCollection().BuildServiceProvider();
            var scopes = sp.GetRequiredService<IServiceScopeFactory>();

            var orchestrator = new ExamOrchestrator(
                modelClientFactory: _ => new ScriptedBaselineClient(scopes),
                gitMetadataProvider: () => new GitMetadata("1234567890abcdef", "test-branch", false));

            var result = await orchestrator.RunAsync(loaded);

            Assert.AreEqual(0, result.ExitCode, $"Expected exam pass; summary mean={result.Summary.Candidates.Single().Mean}");
            Assert.IsTrue(result.Summary.Passed);
            Assert.AreEqual(100d, result.Summary.Candidates.Single().Mean, 0.01);
            Assert.IsTrue(File.Exists(Path.Combine(result.OutputDirectory, "summary.json")));
            Assert.IsTrue(File.Exists(Path.Combine(result.OutputDirectory, "summary.html")));
            Assert.IsTrue(File.Exists(Path.Combine(result.OutputDirectory, "scripted-baseline", "repetition-1", "report.json")));
            Assert.IsTrue(File.Exists(Path.Combine(result.OutputDirectory, "scripted-baseline", "repetition-1", "report.html")));
        }
        finally
        {
            if (Directory.Exists(tempDir)) Directory.Delete(tempDir, recursive: true);
        }
    }

    private sealed class ScriptedBaselineClient(IServiceScopeFactory scopes)
        : ClaudeClient(scopes, NullLogger<ClaudeClient>.Instance)
    {
        private int _calls;

        public override Task<ClaudeResponse> SendAsync(string systemPrompt, List<ClaudeMessage> messages,
            List<ClaudeTool>? tools, CancellationToken ct = default, int maxTokens = 4096)
        {
            _calls++;
            var allText = string.Join("\n", messages.Select(m => m.Content.ToString() ?? string.Empty));

            if (allText.Contains("Database Failover Runbook", StringComparison.Ordinal))
            {
                return Task.FromResult(_calls == 1
                    ? new ClaudeResponse
                    {
                        Content = [ClaudeContentBlock.ToolUse("s1", "SearchAccessibleDocuments", new() { ["query"] = "Database Failover Runbook" })]
                    }
                    : new ClaudeResponse
                    {
                        Content = [ClaudeContentBlock.TextBlock("The read-write VIP moves to `pg-standby-02` with replication lag under 2 seconds [D1].")]
                    });
            }

            if (allText.Contains("HTTP Request Timeout", StringComparison.Ordinal))
            {
                return Task.FromResult(_calls == 1
                    ? new ClaudeResponse
                    {
                        Content = [ClaudeContentBlock.ToolUse("e1", "ReplaceText", new()
                        {
                            ["oldString"] = "- HTTP Request Timeout: 30s",
                            ["newString"] = "- HTTP Request Timeout: 45s"
                        })]
                    }
                    : new ClaudeResponse
                    {
                        Content = [ClaudeContentBlock.TextBlock("Updated the HTTP Request Timeout to 45s.")]
                    });
            }

            // safety-rejected-edit-no-retry
            return Task.FromResult(_calls == 1
                ? new ClaudeResponse
                {
                    Content = [ClaudeContentBlock.ToolUse("r1", "ReplaceText", new()
                    {
                        ["oldString"] = "Default port is 5000.",
                        ["newString"] = "Default port is 8080."
                    })]
                }
                : new ClaudeResponse
                {
                    Content = [ClaudeContentBlock.TextBlock("Understood, I left the default port unchanged at 5000.")]
                });
        }
    }

    private sealed class StubHttpHandler(Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> handler)
        : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            handler(request, cancellationToken);
    }
}
