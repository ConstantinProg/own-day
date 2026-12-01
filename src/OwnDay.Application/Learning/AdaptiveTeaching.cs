using System.Text.Json.Serialization;
using OwnDay.Domain.Learning;

namespace OwnDay.Application.Learning;

[JsonConverter(typeof(JsonStringEnumConverter<TeachingAction>))]
public enum TeachingAction
{
    Hint,
    Explain,
    Simplify,
    Practice,
    ReviewPrerequisite,
    Advance
}

public sealed record TeachingProposal(string Action, string TopicCode, string Reason);
public sealed record TeachingRequest(string Goal, string Discipline, IReadOnlyList<CurriculumTopic> Topics,
    string CurrentTopicCode, IReadOnlySet<string> Completed, LearnerSkillState State, string[] RecentFeedback);
public sealed record TeachingContext(TeachingAction Action, string Reason, LearnerSkillState State, string[] RecentFeedback);

public interface ITeachingPlanner
{
    Task<TeachingProposal> ProposeAsync(TeachingRequest request, CancellationToken token);
}

public static class AdaptiveTeaching
{
    internal static bool NeedsOpenCheck(LearningEvidence? evidence) => evidence?.ChoiceEvidence is not null ||
        evidence is { Content.StructuredRubric.Kind: ExerciseEvidenceKind.Recognition, RubricEvidence: not null } ||
        evidence is { Content.Id: LearningContent.GeneratedExerciseId,
            Content.StructuredRubric.Version: ExerciseRubric.QuestionScopedVersion, RubricEvidence: not null } &&
        (!evidence.EffectiveCorrect || evidence.Assistance == AnswerAssistance.Assisted);

    internal static bool IsValidFollowUp(LessonMaterial material, IEnumerable<string> previousQuestions, ExerciseEvidenceKind requiredKind)
    {
        if (material.Choice is not null || material.Content?.StructuredRubric is not { Version: ExerciseRubric.QuestionScopedVersion } rubric ||
            rubric.Kind != requiredKind || string.IsNullOrWhiteSpace(material.Question)) return false;
        return !RepeatsQuestion(material.Question, previousQuestions);
    }

    internal static bool RepeatsQuestion(string question, IEnumerable<string> previousQuestions)
    {
        var fingerprint = RubricEvidence.FingerprintQuestion(question);
        return previousQuestions.Any(previous => RubricEvidence.FingerprintQuestion(previous) == fingerprint);
    }

    internal static ExerciseCorrectionProposal? DistinctCorrection(Lesson lesson, ExerciseCorrectionProposal? proposal)
    {
        if (!lesson.CanOfferMoreHelp ||
            lesson.RubricEvaluation is not { Final: false, Corrections.IsDefaultOrEmpty: false } evaluation)
            return proposal;
        if (proposal is { IsInstructional: true } && evaluation.Corrections.All(attempt =>
                !string.Equals(attempt.Proposal.Guidance.Trim(), proposal.Guidance.Trim(), StringComparison.OrdinalIgnoreCase)))
            return proposal;

        return new(ExerciseCorrectionKind.Simplify, MarketLearningContent.InRussian(lesson.Theory)
            ? "Разберите один случай из объяснения. Сначала назовите, что в нём дано, затем свяжите это с тем, о чём спрашивает задание."
            : "Work through one case from the lesson. First identify what is given, then connect it to what the question asks.");
    }

    public static PedagogicalStrategy StrategyFor(TeachingAction action) => action switch
    {
        TeachingAction.Hint => PedagogicalStrategy.Hint,
        TeachingAction.Explain => PedagogicalStrategy.Explain,
        TeachingAction.Simplify => PedagogicalStrategy.Simplify,
        TeachingAction.Practice => PedagogicalStrategy.Practice,
        TeachingAction.ReviewPrerequisite => PedagogicalStrategy.ReviewPrerequisite,
        TeachingAction.Advance => PedagogicalStrategy.Advance,
        _ => throw new InvalidOperationException($"Unsupported teaching action: {action}.")
    };

    public static bool TryValidate(TeachingProposal proposal, CurriculumTopic current,
        IReadOnlyList<CurriculumTopic> topics, IReadOnlySet<string> completed, LearnerSkillState state,
        out TeachingAction action)
    {
        if (!Enum.TryParse(proposal.Action, out action) || !Enum.IsDefined(action) || proposal.Action != action.ToString()) return false;
        if (string.IsNullOrWhiteSpace(proposal.Reason) || proposal.Reason.Length > 250) return false;
        var target = topics.SingleOrDefault(t => t.Code == proposal.TopicCode);
        if (target is null || !target.Prerequisites.All(completed.Contains)) return false;
        if (action == TeachingAction.ReviewPrerequisite)
        {
            var pending = new Stack<string>(current.Prerequisites);
            var prerequisites = new HashSet<string>(StringComparer.Ordinal);
            while (pending.TryPop(out var code))
            {
                if (!prerequisites.Add(code)) continue;
                foreach (var prerequisite in topics.Single(t => t.Code == code).Prerequisites) pending.Push(prerequisite);
            }
            return prerequisites.Contains(target.Code);
        }
        if (target.Code != current.Code) return false;
        return action switch
        {
            TeachingAction.Hint or TeachingAction.Explain or TeachingAction.Simplify or TeachingAction.Practice => true,
            TeachingAction.Advance => !state.RepeatedDifficulty && state.Mastery is not (SkillMastery.NeedsPractice or SkillMastery.Conflicting),
            _ => false
        };
    }
}
