using System.Text.Json;
using OwnDay.Application.Learning.Requests;

namespace OwnDay.Infrastructure.Diagnostics;

// References point into the same snapshot. A missing event must never be replaced by a later attempt.
internal sealed class DiagnosticReplay
{
    private readonly Dictionary<Guid, Operation> _operations = [];
    private Guid? _commitEventId;
    private readonly List<Guid> _changes = [];
    private readonly HashSet<string> _gaps = ["partial_initial_state", "best_effort_journal"];

    internal void Include(DiagnosticEvent row, JsonElement data)
    {
        if (row.Code == "transaction_committed") _commitEventId = row.Id;
        if (row.Code == "state_change_committed")
        {
            _changes.Add(row.Id);
            if (!HasDetail(data, "change")) _gaps.Add("missing_transition");
        }
        if (row.Category != "llm" || row.EntityId is not { } id) return;
        if (!_operations.TryGetValue(id, out var operation))
            _operations.Add(id, operation = new(id));
        switch (row.Code)
        {
            case "provider_attempt_admitted":
                if (HasDetail(data, "input")) operation.InputEventId = row.Id;
                break;
            case "provider_proposal":
                if (HasDetail(data, "result")) operation.ResultEventId = row.Id;
                break;
            case "llm_call_started":
                operation.PromptEventId = row.Id;
                if (!HasDetail(data, "messages")) _gaps.Add("missing_prompt");
                break;
            case "llm_response_received":
                operation.ResponseEventId = row.Id;
                if (!HasDetail(data, "text")) _gaps.Add("missing_visible_response");
                break;
            case "provider_attempt_failed":
                operation.FailureEventId = row.Id;
                break;
            case "provider_outcome_unknown":
                operation.UnknownOutcome = true;
                break;
        }
    }

    private static bool HasDetail(JsonElement data, string key) =>
        data.TryGetProperty("detail", out var detail) && detail.ValueKind == JsonValueKind.Object &&
        detail.TryGetProperty(key, out var field) && field.ValueKind != JsonValueKind.Null;

    internal object Manifest(DiagnosticTranscript.Turn? turn)
    {
        if (turn?.Message is null) _gaps.Add("missing_message");
        if (turn?.Outcome is null) _gaps.Add("missing_outcome");
        if (_operations.Count == 0) _gaps.Add("no_recorded_provider_operations");
        foreach (var operation in _operations.Values)
        {
            if (operation.InputEventId is null) _gaps.Add("missing_provider_input");
            if (operation.UnknownOutcome) _gaps.Add("unknown_provider_outcome");
            if (operation.ResultEventId is null && operation.FailureEventId is null) _gaps.Add("missing_provider_result");
        }
        return new
        {
            schemaVersion = 1, status = "partial", gaps = _gaps.Order(StringComparer.Ordinal),
            turn?.RequestId, turn?.Outcome, operations = _operations.Values,
            committedChangeEventIds = _changes,
            initialStateSources = new[] { "provider_attempt_admitted.input", "state_change_committed.change.changes.previous" },
            expectedTransitions = _commitEventId is { } commit ? new[]
            {
                new
                {
                    conditionEventId = commit, contract = "learning_apply",
                    from = LearningRequestStatus.Running, to = LearningRequestStatus.Completed,
                    appliedOperation = "command", atomicReplyIntents = true
                }
            } : []
        };
    }

    private sealed record Operation(Guid AttemptId)
    {
        public Guid? InputEventId { get; set; }
        public Guid? ResultEventId { get; set; }
        public Guid? FailureEventId { get; set; }
        public Guid? PromptEventId { get; set; }
        public Guid? ResponseEventId { get; set; }
        public bool UnknownOutcome { get; set; }
    }
}
