using Aiursoft.AgentKit.Messages;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;

namespace Aiursoft.MarkToHtml.Services.Agent;

/// <summary>
/// Tool result text projection with optional session-local safe failure feedback. The facade
/// serializes registration/dispatch/projection. Batch position plus call ID prevents feedback
/// leaking into later reused IDs. Canonical runner evidence is never rewritten.
/// </summary>
internal sealed class AgentToolResultMapper
{
    internal const string Rejected =
        "REJECTED: User rejected this change. Do NOT retry the same edit. Ask the user what they want instead.";

    internal const string ReadOnlyWriteBlocked =
        "Error: Editing is not permitted in read-only mode. Only the currently open editable document can be modified.";

    private readonly Dictionary<(int Batch, string CallId), Failure> _failures = new();
    private readonly Dictionary<(int Batch, string CallId), string> _conflicts = new();
    private (int Batch, string CallId, string Name)? _active;

    internal Func<string, bool>? IsReadOnlyBlockedWriteTool { get; init; }

    private sealed record Failure(string Code, string Message, string Recovery)
    {
        internal string Text => $"{Code}: {Message} {Recovery}";
    }

    internal void Begin(int batch, string callId, string name) => _active = (batch, callId, name);
    internal void End() => _active = null;

    internal void RecordWriteFailure(string name, bool persistenceStarted)
    {
        if (_active is not { } active || active.Name != name)
            throw new InvalidOperationException("Write failure has no active approved call.");
        _failures.Add((active.Batch, active.CallId), new Failure(
            persistenceStarted ? "DOCUMENT_PERSISTENCE_FAILED" : "WRITE_EXECUTION_FAILED",
            persistenceStarted
                ? "The document persistence stage failed after updating in-memory content. The saved document state is unknown."
                : "The approved write failed during execution. Persistence is not confirmed; in-memory content may already have changed.",
            "Do not blindly repeat this write. ReadFullDocument reads the current in-memory document, not proof of persistence. " +
            "Inspect that content before proposing a corrected edit; if persistence cannot be verified, ask the user to check or reload the saved document. Any new write requires approval."));
    }

    internal void RecordWriteConflict(string name, string conflictMessage)
    {
        if (_active is not { } active || active.Name != name)
            throw new InvalidOperationException("Write conflict has no active approved call.");
        _conflicts[(active.Batch, active.CallId)] = conflictMessage;
    }

    internal bool TryGetConflictError(int batch, ToolResult result, out string error) =>
        _conflicts.TryGetValue((batch, result.CallId), out error!);

    internal string GetText(int batch, ToolResult result)
    {
        if (result.Outcome == ToolOutcome.Failed)
        {
            if (_failures.TryGetValue((batch, result.CallId), out var failure))
                return failure.Text;
            if (result.Error == "Tool unavailable." && IsReadOnlyBlockedWriteTool?.Invoke(result.Name) == true)
                return ReadOnlyWriteBlocked;
        }
        return GetText(result);
    }

    internal static string GetText(ToolResult result) => result.Outcome == ToolOutcome.Rejected
        ? Rejected
        : result.Output is JValue { Type: JTokenType.String } value
            ? value.Value<string>() ?? ""
            : result.Output?.ToString(Formatting.None) ?? result.Error ?? "";
}
