using System.Collections.Immutable;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using OwnDay.Domain;
using OwnDay.Domain.Learning;
using OwnDay.Application.Dialogue;

namespace OwnDay.Application.Learning.Requests;

// Concrete snapshots for Learning provider operations. No Domain
// entity or service scope is retained by a durable step or sent to a provider.
public sealed record LessonSnapshot(Guid Id, UserId UserId, string Topic, string Theory, string Question,
    LessonStatus Status, LessonTeaching? Teaching, InterdisciplinaryPractice? Transfer,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] LearningContent? Content = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] LessonRubricEvaluation? RubricEvaluation = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] AssessmentReviewContext? Review = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] LearningPreferenceValues? ExplanationPreferences = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? FactCheckDiscipline = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] ChoiceResponseContext? ChoiceResponse = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] TeachingAction? AnswerHelp = null)
{
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public ExplanationTurn[]? RecentExplanations { get; init; }

    public static LessonSnapshot ForExplanation(Lesson lesson)
    {
        var recent = lesson.Interactions.Where(item => item.Kind != LessonInteractionKind.FullAnswer)
            .OrderBy(item => item.Id).TakeLast(2)
            .Select(item => new ExplanationTurn(Excerpt(item.Request, 300), Excerpt(item.Explanation, 700))).ToArray();
        return From(lesson) with { RecentExplanations = recent.Length == 0 ? null : recent };
    }

    private static string Excerpt(string text, int limit) => text.Length <= limit ? text
        : text[..(char.IsHighSurrogate(text[limit - 1]) ? limit - 1 : limit)] + "…";

    public static LessonSnapshot From(Lesson lesson) => new(lesson.Id, lesson.UserId, lesson.Topic,
        lesson.Theory, lesson.Question, lesson.Status, lesson.Teaching, lesson.Transfer, lesson.Content, lesson.RubricEvaluation);

    public static LessonSnapshot ForAssessment(Lesson lesson)
    {
        var snapshot = From(lesson) with
        {
            Content = lesson.AssessmentContent,
            AnswerHelp = lesson.AssessmentContent?.StructuredRubric is null ? null
                : !lesson.CanOfferMoreHelp ? TeachingAction.Explain
                : lesson.CorrectionCount > 0 || lesson.Teaching?.Strategy is PedagogicalStrategy.Simplify or PedagogicalStrategy.ReviewPrerequisite
                    ? TeachingAction.Simplify : TeachingAction.Hint
        };
        if (lesson.HasPendingLegacyAssessment)
            snapshot = snapshot with
            {
                RubricEvaluation = lesson.RubricEvaluation! with { Clarification = lesson.Question, AwaitingCorrection = false }
            };
        return snapshot;
    }
}

public sealed record ChoiceResponseContext(ChoiceFormat Format, IReadOnlyList<ChoiceOption> Options,
    ChoiceAttempt? LastAttempt)
{
    public static ChoiceResponseContext From(ChoiceExerciseState choice) =>
        new(choice.Exercise.Format, choice.Exercise.Options, choice.Attempts.LastOrDefault());
}

public sealed record ExplanationTurn(string Request, string Explanation);
public sealed record AssessmentReviewContext(string Argument, string Stage);

public sealed record LessonAssessmentInput(LessonSnapshot Lesson, string Answer);
public sealed record ChoiceInterpretationInput(string Question, ChoiceFormat Format, ImmutableArray<ChoiceOption> Options, string Answer);
public sealed record ChoiceInterpretation(ImmutableArray<int>? SelectedOptions);
public sealed record LessonExplanationInput(LessonSnapshot Lesson, string Request, LessonInteractionKind Kind);
public sealed record TeachingInput(string Goal, string Discipline, CurriculumTopic[] Topics,
    string CurrentTopicCode, string[] Completed, LearnerSkillState State, string[] RecentFeedback)
{
    public TeachingRequest ToRequest() => new(Goal, Discipline, Topics, CurrentTopicCode,
        Completed.ToHashSet(StringComparer.Ordinal), State, RecentFeedback);
}

public sealed class LearningProviderStep
{
    public Guid RequestId { get; set; }
    public int Ordinal { get; init; }
    public string Kind { get; init; } = "";
    public int Version { get; init; } = 1;
    public string Input { get; init; } = "";
    public string Fingerprint { get; init; } = "";
    public string TargetStamp { get; init; } = "";
    public string Targets { get; init; } = "[]";
    public string? Result { get; set; }
    public LessonProviderFailure? Failure { get; set; }

    public T ReadInput<T>() => JsonSerializer.Deserialize<T>(Input, JsonSerializerOptions.Web)
        ?? throw new InvalidOperationException("Missing Learning provider input.");

    public LearningProviderStep WithResult<T>(T result) => new()
    {
        RequestId = RequestId, Ordinal = Ordinal, Kind = Kind, Version = Version, Input = Input,
        Fingerprint = Fingerprint, TargetStamp = TargetStamp, Targets = Targets,
        Result = JsonSerializer.Serialize(result, JsonSerializerOptions.Web)
    };
}

public sealed class LearningProviderRequiredException(LearningProviderStep step, LessonRequest? generation = null) : Exception
{
    public LearningProviderStep Step { get; } = step;
    public LessonRequest? Generation { get; } = generation;
}

public sealed class StaleLearningPreparationException : Exception;

// The existing use cases run to the next external boundary in a short rollback-only
// preparation. A fresh invocation repeats their guards and consumes saved results;
// only a complete invocation may commit Domain effects. This keeps one set of
// use-case rules for legacy commands and the worker, including conditional Adapt.
public sealed class LearningProviderSession(IReadOnlyList<LearningProviderStep> steps, Func<string> targetStamp,
    Func<string>? targets = null, string? preferredLocale = null)
    : ILessonTeacher, ICurriculumPlanner, ITeachingPlanner, ILearningIntentResolver
{
    private const int RequiredStepLimit = 2;
    public const int MaxSteps = RequiredStepLimit + 1;
    public const string ContinuationStep = "generate_followup";
    private int _ordinal;
    private int? _continuationOrdinal;
    public int RemainingSteps => (_continuationOrdinal + 1 ?? RequiredStepLimit) - _ordinal;

    internal void BeginContinuation() => _continuationOrdinal = _ordinal;

    public Task<LearningIntentProposal> ResolveAsync(LearningIntentInput input, CancellationToken token)
    {
        if (_ordinal < steps.Count && steps[_ordinal] is { Kind: "intent" } saved)
        {
            var allowed = input.Allowed.Where(intent => intent < LearningIntent.UseShortAnswer &&
                (intent != LearningIntent.Clarify || input.Allowed.Contains(LearningIntent.Answer) || input.Theory is not null)).ToArray();
            if (allowed.Length != input.Allowed.Length)
            {
                var legacy = input with { Allowed = allowed };
                if (saved.Input == JsonSerializer.Serialize(legacy, JsonSerializerOptions.Web)) input = legacy;
            }
        }
        return ConsumeAsync<LearningIntentProposal>("intent", input, token);
    }

    public Task<LessonMaterial> GenerateAsync(LessonRequest request, CancellationToken token)
    {
        if (request.PreferredChoice is not null && _ordinal < steps.Count && steps[_ordinal] is { Kind: "generate" } saved)
        {
            var legacy = request with { PreferredChoice = null };
            if (saved.Input == JsonSerializer.Serialize(legacy, JsonSerializerOptions.Web)) request = legacy;
        }
        return ConsumeAsync<LessonMaterial>(_continuationOrdinal is null ? "generate" : ContinuationStep, request, token);
    }

    public Task<LessonAssessment> AssessAsync(Lesson lesson, string answer, CancellationToken token) =>
        AssessAsync(LessonSnapshot.ForAssessment(lesson), answer, token);

    public Task<LessonAssessment> AssessAsync(LessonSnapshot lesson, string answer, CancellationToken token) =>
        ConsumeAsync<LessonAssessment>("assess", new LessonAssessmentInput(lesson, answer), token);

    public Task<ChoiceInterpretation> InterpretChoiceAsync(ChoiceInterpretationInput input, CancellationToken token) =>
        ConsumeAsync<ChoiceInterpretation>("interpret_choice", input, token);

    public Task<LessonExplanation> ExplainAsync(Lesson lesson, string request, LessonInteractionKind kind, CancellationToken token) =>
        ExplainAsync(LessonSnapshot.From(lesson), request, kind, token);

    public Task<LessonExplanation> ExplainAsync(LessonSnapshot lesson, string request, LessonInteractionKind kind, CancellationToken token) =>
        ConsumeAsync<LessonExplanation>("explain", new LessonExplanationInput(lesson, request, kind), token);

    public Task<CurriculumProposal> PlanAsync(CurriculumRequest request, CancellationToken token) =>
        ConsumeAsync<CurriculumProposal>("plan", request, token);

    public Task<TeachingProposal> ProposeAsync(TeachingRequest request, CancellationToken token) =>
        ConsumeAsync<TeachingProposal>("teach", new TeachingInput(request.Goal, request.Discipline, request.Topics.ToArray(),
            request.CurrentTopicCode, request.Completed.Order(StringComparer.Ordinal).ToArray(), request.State, request.RecentFeedback), token);

    public void EnsureComplete()
    {
        if (_ordinal != steps.Count) throw new StaleLearningPreparationException();
    }

    private Task<T> ConsumeAsync<T>(string kind, object input, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        var json = JsonSerializer.Serialize(input, JsonSerializerOptions.Web);
        if (preferredLocale is "en" or "ru" && kind is "generate" or ContinuationStep or "assess" or "explain" or "plan" or "teach")
        {
            var localized = JsonNode.Parse(json)!.AsObject();
            localized["preferredLocale"] = preferredLocale;
            json = localized.ToJsonString(JsonSerializerOptions.Web);
        }
        var fingerprint = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(json)));
        var stamp = targetStamp();
        if (RemainingSteps <= 0 || _ordinal >= MaxSteps)
            throw new InvalidOperationException("Learning command exceeded its provider step limit.");
        var ordinal = _ordinal++;
        if (ordinal == steps.Count)
            throw new LearningProviderRequiredException(new()
            {
                Ordinal = ordinal, Kind = kind, Input = json, Fingerprint = fingerprint, TargetStamp = stamp,
                Targets = targets?.Invoke() ?? "[]"
            }, input as LessonRequest);
        var step = steps[ordinal];
        if (step.Ordinal != ordinal || step.Version != 1 || step.Kind != kind || step.Fingerprint != fingerprint || step.TargetStamp != stamp)
            throw new StaleLearningPreparationException();
        if (step.Failure is { } failure) throw new LessonProviderException(failure);
        if (step.Result is null) throw new LearningProviderRequiredException(step);
        return Task.FromResult(JsonSerializer.Deserialize<T>(step.Result, JsonSerializerOptions.Web)
            ?? throw new InvalidOperationException("Missing Learning provider result."));
    }
}
