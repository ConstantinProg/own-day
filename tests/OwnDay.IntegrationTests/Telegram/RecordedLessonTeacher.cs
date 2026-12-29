using System.Text.Json;
using System.Text.Json.Nodes;
using OwnDay.Application.Learning;
using OwnDay.Application.Learning.Requests;
using OwnDay.Domain.Learning;

namespace OwnDay.IntegrationTests.Telegram;

// Bind a fake to one physical attempt. The caller chooses the retry explicitly.
internal sealed class RecordedLessonTeacher : ILessonTeacher
{
    private readonly JsonElement _input;
    private readonly JsonElement? _result;
    private readonly string _kind;
    private readonly LessonProviderFailure? _failure;

    internal RecordedLessonTeacher(JsonElement package, Guid attemptId)
    {
        var replay = package.GetProperty("replay");
        if (replay.GetProperty("schemaVersion").GetInt32() != 1) throw new InvalidDataException();
        var operation = replay.GetProperty("operations").EnumerateArray()
            .Single(item => item.GetProperty("attemptId").GetGuid() == attemptId);
        if (operation.GetProperty("unknownOutcome").GetBoolean()) throw new InvalidDataException("Unknown provider outcome.");
        JsonElement Data(string pointer, string code)
        {
            var id = operation.GetProperty(pointer).GetGuid();
            return package.GetProperty("timeline").EnumerateArray().Single(row =>
                row.GetProperty("id").GetGuid() == id && row.GetProperty("entityId").GetGuid() == attemptId &&
                row.GetProperty("code").GetString() == code).GetProperty("data");
        }
        var admission = Data("inputEventId", "provider_attempt_admitted");
        var detail = admission.GetProperty("detail");
        if (detail.GetProperty("version").GetInt32() != 1) throw new InvalidDataException();
        _kind = admission.GetProperty("fields").GetProperty("kind").GetString()!;
        _input = detail.GetProperty("input").Clone();
        if (operation.GetProperty("resultEventId").ValueKind == JsonValueKind.String)
            _result = Data("resultEventId", "provider_proposal").GetProperty("detail").GetProperty("result").Clone();
        else if (operation.GetProperty("failureEventId").ValueKind == JsonValueKind.String)
            _failure = Enum.Parse<LessonProviderFailure>(Data("failureEventId", "provider_attempt_failed")
                .GetProperty("fields").GetProperty("error").GetString()!);
        else throw new InvalidDataException("Missing provider result.");
    }

    internal T Input<T>() => _input.Deserialize<T>(JsonSerializerOptions.Web)!;

    private Task<T> ReadAsync<T>(string kind, object input, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        var actual = JsonSerializer.SerializeToNode(input, JsonSerializerOptions.Web)!.AsObject();
        if (_input.TryGetProperty("preferredLocale", out var locale)) actual["preferredLocale"] = locale.GetString();
        if (_kind != kind || !JsonElement.DeepEquals(_input, JsonSerializer.SerializeToElement(actual)))
            throw new InvalidDataException("Unexpected replay input.");
        if (_failure is { } failure) throw new LessonProviderException(failure);
        return Task.FromResult(_result!.Value.Deserialize<T>(JsonSerializerOptions.Web)!);
    }

    public Task<LessonMaterial> GenerateAsync(LessonRequest request, CancellationToken token) =>
        ReadAsync<LessonMaterial>(_kind == LearningProviderSession.ContinuationStep ? _kind : "generate", request, token);

    public Task<LessonAssessment> AssessAsync(LessonSnapshot lesson, string answer, CancellationToken token) =>
        ReadAsync<LessonAssessment>("assess", new LessonAssessmentInput(lesson, answer), token);

    public Task<LessonAssessment> AssessAsync(Lesson lesson, string answer, CancellationToken token) =>
        AssessAsync(LessonSnapshot.ForAssessment(lesson), answer, token);

    public Task<LessonExplanation> ExplainAsync(Lesson lesson, string request, LessonInteractionKind kind, CancellationToken token) =>
        throw new NotSupportedException();
}
