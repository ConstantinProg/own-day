using System.Text.Json;

namespace OwnDay.Infrastructure.Diagnostics;

internal sealed class DiagnosticTranscript
{
    private readonly Dictionary<Guid, Turn> _turns = [];

    internal IEnumerable<Turn> Turns => _turns.Values;

    internal void Include(DiagnosticEvent row, JsonElement data)
    {
        if (row.RequestId is not { } requestId) return;
        if (!_turns.TryGetValue(requestId, out var turn))
        {
            turn = new(requestId, row.CorrelationId);
            _turns.Add(requestId, turn);
        }
        turn.EventIds.Add(row.Id);
        var detail = Child(data, "detail");
        var fields = Child(data, "fields");
        switch (row.Code)
        {
            case "request_received":
                turn.Message = Read(detail, "text") ?? Read(detail, "action") ?? turn.Message;
                break;
            case "dialogue_interpreted":
                turn.Intent = Read(fields, "kind") ?? Read(fields, "status");
                turn.LessonId = row.EntityId;
                break;
            case "answer_followup_proposed":
                turn.LessonId = row.EntityId;
                turn.Assessment = Read(detail, "assessmentResult");
                turn.ProposedAction = Read(detail, "fallback") ?? Read(detail, "continuation") ?? Read(fields, "kind");
                break;
            case "request_completed":
                turn.Outcome = Read(fields, "status");
                break;
            case "outbox_committed" when row.EntityId is { } id:
                turn.Replies.Add(new(id, Read(detail, "text")));
                break;
            case "telegram_api_acknowledged" when row.EntityId is { } acknowledged:
                turn.AcknowledgedOutboxIds.Add(acknowledged);
                break;
        }
    }

    private static JsonElement Child(JsonElement parent, string name) =>
        parent.ValueKind == JsonValueKind.Object && parent.TryGetProperty(name, out var value) ? value : default;

    private static string? Read(JsonElement parent, string name) =>
        Child(parent, name) is { ValueKind: JsonValueKind.String } value ? value.GetString() : null;

    internal sealed record Reply(Guid OutboxId, string? Text);

    internal sealed record Turn(Guid RequestId, Guid CorrelationId)
    {
        public string? Message { get; set; }
        public string? Intent { get; set; }
        public Guid? LessonId { get; set; }
        public string? Assessment { get; set; }
        public string? ProposedAction { get; set; }
        public string? Outcome { get; set; }
        public List<Reply> Replies { get; } = [];
        public List<Guid> AcknowledgedOutboxIds { get; } = [];
        public List<Guid> EventIds { get; } = [];
    }
}
