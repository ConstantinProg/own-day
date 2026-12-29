using OwnDay.Domain.Learning;

namespace OwnDay.Application.Learning;

public enum GoalAssessmentStatus { Unavailable, Available, Confirmed }

public sealed record GoalAssessmentHistory(bool Confirmed, Skill? Skill, string[] RecentQuestions, int LatestAttempt);

public sealed partial class CurriculumService
{
    private async Task<CurriculumResult> ContinueCompletedRouteAsync(LearningProgram program, IReadOnlySet<string> completed,
        bool startAssessment, CancellationToken token)
    {
        if (!program.CanAssessGoal(completed)) return new CurriculumResult.RouteCompleted();
        var route = program.CurrentRoute;
        var history = await store.GoalAssessmentsAsync(program.UserId, program.Id, route.Version, token);
        if (history.Confirmed) return new CurriculumResult.RouteCompleted(GoalAssessmentStatus.Confirmed);
        if (!startAssessment) return new CurriculumResult.RouteCompleted(GoalAssessmentStatus.Available);

        var topic = MarketLearningContent.InRussian(program.Goal) ? "Итоговая проверка" : "Final assessment";
        try
        {
            var profile = await knowledge.PersonalizationAsync(program.UserId, token, program.Discipline);
            var request = new LessonRequest(topic, LessonProgramContext.From(program) with { GoalCriterion = program.GoalCriterion },
                Personalization: profile.ForGeneration())
            {
                GoalAssessmentTopics = route.Topics.Select(item => item.Title).ToArray(),
                PracticeEvidenceKind = ExerciseEvidenceKind.Application,
                PreviousQuestions = history.RecentQuestions.Length == 0 ? null : history.RecentQuestions
            };
            var material = await teacher.GenerateAsync(request, token);
            token.ThrowIfCancellationRequested();
            if (!AdaptiveTeaching.IsValidFollowUp(material, history.RecentQuestions, ExerciseEvidenceKind.Application))
                return new CurriculumResult.ProviderUnavailable();
            var lesson = material.CreateLesson(program.UserId, topic);
            lesson.LinkGoalAssessment(program, completed, checked(history.LatestAttempt + 1));
            if (history.Skill is not null) lesson.LinkToSkill(history.Skill);
            else await knowledge.AttachAsync(lesson, program.GoalCriterion!, token);
            token.ThrowIfCancellationRequested();
            lessons.Add(lesson);
            return new CurriculumResult.Lesson(LearningService.Material(lesson));
        }
        catch (Exception exception) when (exception is LessonProviderException or ArgumentException)
        {
            return new CurriculumResult.ProviderUnavailable();
        }
    }
}
