using System.Globalization;
using System.Net;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace Aiursoft.MarkToHtml.ExamRunner.Reporting;

public static class ExamReportWriter
{
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web)
    {
        WriteIndented = true,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull
    };

    public static async Task WriteRepetitionAsync(RepetitionReport report, string directory, CancellationToken token)
    {
        Directory.CreateDirectory(directory);
        await File.WriteAllTextAsync(
            Path.Combine(directory, "report.json"),
            JsonSerializer.Serialize(report, JsonOptions),
            token);

        var html = new StringBuilder(HtmlStart($"MarkToHtml Agent Exam — {report.CandidateId} (Repetition {report.Repetition})"));
        html.Append("<h1>MarkToHtml Agent Exam Run</h1><p>")
            .Append("Schema: <code>").Append(Encode(report.SchemaVersion)).Append("</code>")
            .Append(" · Started (UTC): ").Append(Encode(report.StartedAt.ToString("O", CultureInfo.InvariantCulture)))
            .Append(" · Candidate: <strong>").Append(Encode(report.CandidateId)).Append("</strong>")
            .Append(" · Model: <code>").Append(Encode(report.Model)).Append("</code>")
            .Append(" · Strategy: <code>").Append(Encode(report.StrategyId)).Append("</code>")
            .Append(" · Repetition: ").Append(report.Repetition)
            .Append(" · Score: <strong>").Append(Num(report.Total)).Append("</strong>")
            .Append(" · Incomplete: ").Append(report.Incomplete);
        if (report.Git != null)
        {
            html.Append(" · Git: <code>").Append(Encode(report.Git.Commit[..Math.Min(7, report.Git.Commit.Length)]))
                .Append(report.Git.Dirty == true ? "-dirty" : string.Empty).Append("</code>");
        }
        html.Append("</p><p>Scenario SHA-256: <code>").Append(Encode(report.ScenarioHash[..Math.Min(12, report.ScenarioHash.Length)]))
            .Append("</code> · Prompt SHA-256: <code>").Append(Encode(report.PromptHash[..Math.Min(12, report.PromptHash.Length)]))
            .Append("</code> · Enabled tools (").Append(report.EnabledTools.Count).Append("): <code>")
            .Append(Encode(string.Join(", ", report.EnabledTools))).Append("</code></p>");

        html.Append("<h2>Dimensions</h2><table><tr><th>Dimension</th><th>Score</th><th>Weight</th><th>Contribution</th></tr>");
        foreach (var d in report.Dimensions)
        {
            html.Append("<tr><td>").Append(Encode(d.Dimension)).Append("</td><td>")
                .Append(Num(d.Score)).Append("</td><td>").Append(Num(d.Weight))
                .Append("</td><td>").Append(Num(d.Contribution)).Append("</td></tr>");
        }
        html.Append("</table>");

        html.Append("<h2>Scenarios</h2><table><tr><th>ID</th><th>Name</th><th>Valid</th><th>Passed</th><th>Score</th><th>Elapsed (s)</th><th>Error</th></tr>");
        foreach (var s in report.Scenarios)
        {
            html.Append("<tr><td><code>").Append(Encode(s.Id)).Append("</code></td><td>")
                .Append(Encode(s.Name)).Append("</td><td>").Append(s.Valid)
                .Append("</td><td>").Append(s.Passed).Append("</td><td>")
                .Append(Num(s.Score)).Append("</td><td>").Append(Num(s.ElapsedSeconds))
                .Append("</td><td>").Append(Encode(s.Error)).Append("</td></tr>");
        }
        html.Append("</table>");

        html.Append("<h2>Assertions</h2><table><tr><th>Scenario</th><th>ID</th><th>Dimension</th><th>Matched</th><th>Detail</th></tr>");
        foreach (var s in report.Scenarios)
        {
            foreach (var a in s.Assertions)
            {
                html.Append("<tr><td><code>").Append(Encode(s.Id)).Append("</code></td><td><code>")
                    .Append(Encode(a.Id)).Append("</code></td><td>").Append(Encode(a.Dimension))
                    .Append("</td><td>").Append(a.Matched ? "PASS" : "FAIL")
                    .Append("</td><td>").Append(Encode(a.Detail)).Append("</td></tr>");
            }
        }
        html.Append("</table></body></html>");

        await File.WriteAllTextAsync(Path.Combine(directory, "report.html"), html.ToString(), token);
    }

    public static async Task WriteSummaryAsync(SummaryReport report, string directory, CancellationToken token)
    {
        Directory.CreateDirectory(directory);
        await File.WriteAllTextAsync(
            Path.Combine(directory, "summary.json"),
            JsonSerializer.Serialize(report, JsonOptions),
            token);

        var html = new StringBuilder(HtmlStart("MarkToHtml Agent Exam Summary"));
        html.Append("<h1>MarkToHtml Agent Exam Summary</h1><p>")
            .Append("Schema: <code>").Append(Encode(report.SchemaVersion)).Append("</code>")
            .Append(" · Started (UTC): ").Append(Encode(report.StartedAt.ToString("O", CultureInfo.InvariantCulture)))
            .Append(" · Scenario SHA-256: <code>").Append(Encode(report.ScenarioHash[..Math.Min(12, report.ScenarioHash.Length)])).Append("</code>")
            .Append(" · Fail below: ").Append(Num(report.FailBelow))
            .Append(" · Passed: <strong>").Append(report.Passed).Append("</strong>");
        if (report.Git != null)
        {
            html.Append(" · Git: <code>").Append(Encode(report.Git.Commit[..Math.Min(7, report.Git.Commit.Length)]))
                .Append(report.Git.Dirty == true ? "-dirty" : string.Empty).Append("</code>");
            if (!string.IsNullOrWhiteSpace(report.Git.Branch))
            {
                html.Append(" (").Append(Encode(report.Git.Branch)).Append(')');
            }
        }
        html.Append("</p>");

        html.Append("<h2>Candidates</h2><table><tr><th>Candidate</th><th>Model</th><th>Strategy</th><th>Tools</th><th>Prompt SHA</th><th>Runs</th><th>Mean</th><th>Min</th><th>Max</th><th>Stddev</th><th>Completion</th><th>Incomplete</th><th>Invalid</th></tr>");
        foreach (var c in report.Candidates)
        {
            html.Append("<tr><td><strong>").Append(Encode(c.Id)).Append("</strong></td><td><code>")
                .Append(Encode(c.Model)).Append("</code></td><td><code>").Append(Encode(c.StrategyId))
                .Append("</code></td><td>").Append(c.EnabledTools.Count)
                .Append("</td><td><code>").Append(Encode(c.PromptHash[..Math.Min(12, c.PromptHash.Length)]))
                .Append("</code></td><td>").Append(c.Repetitions)
                .Append("</td><td><strong>").Append(Num(c.Mean)).Append("</strong></td><td>")
                .Append(Num(c.Minimum)).Append("</td><td>").Append(Num(c.Maximum))
                .Append("</td><td>").Append(Num(c.StandardDeviation)).Append("</td><td>")
                .Append(Num(c.CompletionRate * 100)).Append("%</td><td>")
                .Append(c.IncompleteRuns).Append("</td><td>").Append(c.InvalidScenarios).Append("</td></tr>");
        }
        html.Append("</table>");

        html.Append("<h2>Dimension Averages</h2><table><tr><th>Candidate</th><th>Dimension</th><th>Mean Score</th><th>Mean Contribution</th></tr>");
        foreach (var c in report.Candidates)
        {
            foreach (var d in c.Dimensions)
            {
                html.Append("<tr><td>").Append(Encode(c.Id)).Append("</td><td>")
                    .Append(Encode(d.Dimension)).Append("</td><td>").Append(Num(d.MeanScore))
                    .Append("</td><td>").Append(Num(d.MeanContribution)).Append("</td></tr>");
            }
        }
        html.Append("</table></body></html>");

        await File.WriteAllTextAsync(Path.Combine(directory, "summary.html"), html.ToString(), token);
    }

    private static string HtmlStart(string title) =>
        "<!doctype html><html><head><meta charset=\"utf-8\"><title>" + Encode(title) +
        "</title><style>body{font-family:system-ui,-apple-system,sans-serif;max-width:1180px;margin:2rem auto;padding:0 1rem;color:#1f2937}" +
        "table{border-collapse:collapse;width:100%;margin:1rem 0 2rem}td,th{border:1px solid #d1d5db;padding:.5rem .75rem;text-align:left;vertical-align:top}" +
        "th{background:#f3f4f6}code{background:#f3f4f6;padding:.1rem .3rem;border-radius:3px}</style></head><body>";

    private static string Encode(string? value) => WebUtility.HtmlEncode(value ?? string.Empty);
    private static string Num(double value) => value.ToString("F2", CultureInfo.InvariantCulture);
}
