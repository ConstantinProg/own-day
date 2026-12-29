using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using OwnDay.Application.Learning;
using OwnDay.Application.Learning.Requests;
using OwnDay.Domain.Learning;
using Xunit;

namespace OwnDay.IntegrationTests.Telegram;

public sealed partial class PostgresLearningProviderTests
{
    [Fact]
    public async Task FindLatestAsync_SimultaneousAssessments_RequiresExplicitLesson()
    {
        await using var db = Open();
        var skill = Skill.Create(_user, "Fractions");
        db.Add(skill);
        Lesson Add(string question)
        {
            var lesson = Lesson.Start(_user, "Fractions", "Theory", question);
            lesson.LinkToSkill(skill);
            lesson.Complete("Answer", "Feedback", true);
            db.AddRange(lesson, LearningEvidence.FromAnswer(lesson, _now, "fixture"));
            return lesson;
        }
        var first = Add("Compare");
        Add("Add");
        await db.SaveChangesAsync();
        var store = new OwnDay.Infrastructure.Persistence.EfAssessmentReviewStore(db);
        Assert.Null(await store.FindLatestAsync(_user, null, default));
        Assert.Equal(first.Id, (await store.FindAsync(_user, first.Id, default))?.Lesson.Id);
    }

    [Theory]
    [InlineData(false, true)]
    [InlineData(true, true)]
    [InlineData(true, false)]
    public async Task Post_AppealVerifiesAgainstOriginalRubric_PreservesInitialGradeAndRecalculatesProgress(bool natural, bool openDetails)
    {
        var probe = new Probe("")
        {
            Material = new("Stable keys identify corresponding items.", "Why use stable keys?")
            {
                Content = new("keys", "rubric-v1", LearningContentKind.StructuredExercise,
                    "Understand stable keys", "Explain identity", "Explain how a key preserves identity across reordering.",
                    new(1, ExerciseEvidenceKind.Understanding, [new("identity", "Explain identity across reordering.")]))
            },
            Assessment = (snapshot, _) => new LessonAssessment("Assessment basis", snapshot.Review is not null)
            {
                Rubric = new([new("identity", snapshot.Review is null ? RubricCriterionResult.Unclear : RubricCriterionResult.Met,
                    "The answer connects stable identity to reordering.")])
            }
        };
        Guid id;
        using (var host = ConsultationHost(probe))
        using (var client = host.CreateClient())
        {
            string[] turns = ["Хочу изучить TypeScript", "Разбирать списки React", "Начинаю с нуля", "Продолжим", "К упражнению",
                "/answer React keeps each item's identity.", "/answer The key persists when the list is reordered."];
            for (var index = 0; index < turns.Length; index++) await SendEnglishAsync(client, index + 1, turns[index]);
            await using var db = Open();
            var original = await db.Set<LearningEvidence>().SingleAsync();
            id = original.LessonId;
            Assert.Equal(AnswerAssessmentStatus.Inconclusive, original.AssessmentStatus);
            Assert.Empty(await db.Set<ReviewSchedule>().ToListAsync());
        }

        var appealId = openDetails ? 9 : 8;
        const string reason = "Связь с перестановкой указана в уточнении";
        var appeal = natural ? $"оспорить оценку {reason}" : $"/learn_appeal {id} | 0 | {reason}";
        using (var host = ConsultationHost(probe))
        using (var client = host.CreateClient())
        {
            if (openDetails) await SendEnglishAsync(client, 8, "оспорить оценку");
            Assert.Equal(2, probe.AssessedAnswers.Count);
        }
        using (var host = Host(probe, worker: false, publicIngress: true, interceptor: new RejectBoundary("apply"),
            configure: options => { options.Enabled = true; options.DialogueEnabled = true; }))
        using (var client = host.CreateClient())
        {
            using var accepted = await PostPublicAsync(client, appealId, appeal);
            accepted.EnsureSuccessStatusCode();
            using var scope = host.Services.CreateScope();
            var lease = (await scope.ServiceProvider.GetRequiredService<ILearningRequestStore>().ClaimAsync(TimeSpan.FromMinutes(1), default))!;
            await Assert.ThrowsAsync<InvalidOperationException>(() =>
                scope.ServiceProvider.GetRequiredService<LearningRequestProcessor>().ProcessAsync(lease, 3, default));
        }
        await using (var db = Open())
        {
            Assert.Null((await db.Set<LearningEvidence>().SingleAsync()).ReviewHistory);
            Assert.Empty(await db.Set<ReviewSchedule>().ToListAsync());
            await db.Database.ExecuteSqlRawAsync("UPDATE learning_requests SET lease_until = clock_timestamp() - interval '1 second' WHERE status = 2");
        }
        using (var host = ConsultationHost(probe))
        using (var client = host.CreateClient())
        {
            await WaitAllPublicAsync(appealId);
            await SendEnglishAsync(client, appealId + 1, $"/learn_appeal {id} | 0 | Другая формулировка");
            using var duplicate = await PostPublicAsync(client, appealId, appeal);
            duplicate.EnsureSuccessStatusCode();
            await SendEnglishAsync(client, appealId + 2, "/learn_progress");
            await TelegramCurriculumFixture.PostAsync(client, appealId + 3, 202, $"/learn_appeal {id} | 1 | Попытка другого владельца");
            await WaitAllPublicAsync(appealId + 3);
        }

        await using var result = Open();
        var evidence = await result.Set<LearningEvidence>().SingleAsync();
        Assert.Equal(AnswerAssessmentStatus.Inconclusive, evidence.AssessmentStatus);
        Assert.False(evidence.AssessedCorrect);
        Assert.True(evidence.EffectiveCorrect);
        Assert.Equal(reason, Assert.Single(evidence.ReviewHistory!.Revisions).Argument);
        Assert.Equal(AssessmentReviewOutcome.Changed, Assert.Single(evidence.ReviewHistory!.Revisions).Outcome);
        Assert.Equal(evidence.ObservedAt.AddDays(1), (await result.Set<ReviewSchedule>().SingleAsync()).DueAt);
        Assert.Equal(SkillMastery.Developing, LearnerSkillState.Evaluate([evidence]).Mastery);
        Assert.Equal(4, probe.AssessedAnswers.Count);
        var reviews = probe.AssessedLessons.Where(snapshot => snapshot.Review is not null).ToArray();
        Assert.Equal(new[] { "Reassessment", "Independent verification" }, reviews.Select(snapshot => snapshot.Review!.Stage));
        Assert.All(reviews, snapshot =>
        {
            Assert.Null(snapshot.RubricEvaluation);
            Assert.Equal(id, snapshot.Id);
            Assert.Equal(reason, snapshot.Review!.Argument);
            Assert.Equal("identity", Assert.Single(snapshot.Content!.StructuredRubric!.Criteria).Code);
        });
        Assert.All(probe.AssessedAnswers.Skip(2), answer =>
        {
            Assert.Contains("React keeps each item's identity.", answer);
            Assert.Contains("The key persists when the list is reordered.", answer);
        });
        Assert.Contains(await result.TelegramOutboxMessages.Select(message => message.Text).ToListAsync(),
            text => text.Contains("Route questions credited: 1/1", StringComparison.Ordinal));
        Assert.False(result.Database.HasPendingModelChanges());
    }
}
