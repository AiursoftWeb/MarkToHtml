using Aiursoft.AgentKit.Evaluator;
using Aiursoft.MarkToHtml.AgentExam;
using Aiursoft.MarkToHtml.ExamRunner.Configuration;
using Aiursoft.MarkToHtml.ExamRunner.Execution;
using Newtonsoft.Json;

namespace Aiursoft.MarkToHtml.ExamRunner;

public static class Program
{
    public static async Task<int> Main(string[] args)
    {
        if (args.Length == 0 || args is ["--offline"])
        {
            return await RunOfflineContractExamAsync();
        }

        if (args is ["--config", var configurationPath])
        {
            using var cancellation = new ConsoleCancellation();
            try
            {
                var configuration = await ExamConfigurationLoader.LoadAsync(
                    configurationPath,
                    cancellation.Token);
                var result = await new ExamOrchestrator().RunAsync(
                    configuration,
                    cancellation.Token);
                Console.WriteLine($"Agent exam reports: {result.OutputDirectory}");
                return result.ExitCode;
            }
            catch (OperationCanceledException)
            {
                Console.Error.WriteLine("Agent exam was cancelled.");
                return 1;
            }
            catch (Exception exception)
            {
                Console.Error.WriteLine(exception.Message);
                return 1;
            }
        }

        Console.Error.WriteLine("Usage:");
        Console.Error.WriteLine("  dotnet run --project src/Aiursoft.MarkToHtml.ExamRunner                      # Offline deterministic contract exam");
        Console.Error.WriteLine("  dotnet run --project src/Aiursoft.MarkToHtml.ExamRunner -- --config <path>   # Live baseline exam against candidate model(s)");
        return 2;
    }

    private static async Task<int> RunOfflineContractExamAsync()
    {
        try
        {
            var executor = new ExamExecutor();
            var results = new List<EvaluationCaseResult>();
            foreach (var scenario in Enum.GetValues<ExamScenario>())
            {
                var result = await executor.RunAsync(scenario);
                results.Add(result);
                Console.Error.WriteLine($"{result.CaseId}: {(result.Valid && result.Passed ? "PASS" : "FAIL")} " +
                                        $"({result.Assertions.Count(assertion => assertion.Matched)}/{result.Assertions.Count} assertions)");
            }
            // stdout is machine-readable JSON; human status goes to stderr. Never writes reports.
            Console.WriteLine(JsonConvert.SerializeObject(results, Formatting.Indented));
            return results.All(result => result.Valid && result.Passed) ? 0 : 1;
        }
        catch (Exception exception)
        {
            Console.Error.WriteLine($"Offline exam failed: {exception.GetType().Name}");
            return 1;
        }
    }

    private sealed class ConsoleCancellation : IDisposable
    {
        private readonly CancellationTokenSource _source = new();

        public ConsoleCancellation() => Console.CancelKeyPress += OnCancelKeyPress;

        public CancellationToken Token => _source.Token;

        private void OnCancelKeyPress(object? sender, ConsoleCancelEventArgs eventArgs)
        {
            eventArgs.Cancel = true;
            _source.Cancel();
        }

        public void Dispose()
        {
            Console.CancelKeyPress -= OnCancelKeyPress;
            _source.Dispose();
        }
    }
}
