using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using OwnDay.Application.Learning.Requests;
using OwnDay.Domain;
using OwnDay.Domain.Learning;
using OwnDay.Infrastructure.Persistence;
using Xunit;

namespace OwnDay.IntegrationTests.Persistence;

public sealed class PostgresLearningTests
{
    [Fact]
    [Trait("Requires", "PostgreSQL via OWNDAY_TEST_POSTGRES_CONNECTION")]
    public async Task Migrate_ThirdProviderStepStored_RejectsDowngradeAndPreservesHistory()
    {
        var connection = Environment.GetEnvironmentVariable("OWNDAY_TEST_POSTGRES_CONNECTION") ??
            throw new InvalidOperationException("OWNDAY_TEST_POSTGRES_CONNECTION is required.");
        var schema = "ownday_test_" + Guid.NewGuid().ToString("N");
        await using var admin = new OwnDayDbContext(new DbContextOptionsBuilder<OwnDayDbContext>().UseNpgsql(connection).Options);
#pragma warning disable EF1003 // Schema name is generated from a GUID.
        await admin.Database.ExecuteSqlRawAsync("CREATE SCHEMA " + schema);
#pragma warning restore EF1003
        try
        {
            using var pool = new PostgresTestPool(connection + ";Search Path=" + schema);
            var options = new DbContextOptionsBuilder<OwnDayDbContext>().UseNpgsql(pool.ConnectionString).Options;
            await using var db = new OwnDayDbContext(options);
            const string migration = "20261121000000_AllowLearningAnswerContinuation";
            var previous = db.Database.GetMigrations().TakeWhile(id => id != migration).Last();
            var migrator = db.GetService<IMigrator>();
            await migrator.MigrateAsync(migration);
            var now = DateTime.UnixEpoch;
            var request = new LearningRequest
            {
                UserId = new UserId(101), Sequence = 1, SourceKey = "rollback", NormalizedInput = "{}",
                ReceivedAt = now, CompletedAt = now, AvailableAt = now
            };
            var step = new LearningProviderStep { RequestId = request.Id, Ordinal = 2, Kind = LearningProviderSession.ContinuationStep };
            var attempt = new LearningProviderAttempt
            {
                RequestId = request.Id, Ordinal = step.Ordinal, Number = 1, LeaseToken = Guid.NewGuid(),
                StartedAt = now, FinishedAt = now, Outcome = "succeeded"
            };
            db.AddRange(request, step, attempt);
            await db.SaveChangesAsync();

            var exception = await Assert.ThrowsAsync<Npgsql.PostgresException>(() => migrator.MigrateAsync(previous));
            Assert.Contains("Keep the additive schema", exception.MessageText, StringComparison.Ordinal);
            Assert.Contains(migration, await db.Database.GetAppliedMigrationsAsync());
            Assert.Equal(step.Ordinal, (await db.Set<LearningProviderStep>().AsNoTracking().SingleAsync()).Ordinal);
            Assert.Equal(attempt.Id, (await db.Set<LearningProviderAttempt>().AsNoTracking().SingleAsync()).Id);
        }
        finally
        {
#pragma warning disable EF1003 // Same GUID-derived schema name.
            await admin.Database.ExecuteSqlRawAsync("DROP SCHEMA " + schema + " CASCADE");
#pragma warning restore EF1003
        }
    }

    [Fact]
    [Trait("Requires", "PostgreSQL via OWNDAY_TEST_POSTGRES_CONNECTION")]
    public async Task Migrate_StoredPresentation_PreservesLessonDataAndRebuildsContextOnDowngrade()
    {
        var connection = Environment.GetEnvironmentVariable("OWNDAY_TEST_POSTGRES_CONNECTION") ??
            throw new InvalidOperationException("OWNDAY_TEST_POSTGRES_CONNECTION is required.");
        var schema = "ownday_test_" + Guid.NewGuid().ToString("N");
        await using var admin = new OwnDayDbContext(new DbContextOptionsBuilder<OwnDayDbContext>().UseNpgsql(connection).Options);
#pragma warning disable EF1003 // Schema name is generated from a GUID.
        await admin.Database.ExecuteSqlRawAsync("CREATE SCHEMA " + schema);
#pragma warning restore EF1003
        try
        {
            using var pool = new PostgresTestPool(connection + ";Search Path=" + schema);
            var options = new DbContextOptionsBuilder<OwnDayDbContext>().UseNpgsql(pool.ConnectionString).Options;
            await using var db = new OwnDayDbContext(options);
            var migrator = db.GetService<IMigrator>();
            const string previousMigration = "20261105164833_AddLessonDialogue";
            await migrator.MigrateAsync(previousMigration);
            // Only these states existed in the historical schema being seeded.
            LessonStatus[] historicalStatuses = [LessonStatus.AwaitingAnswer, LessonStatus.Paused, LessonStatus.Completed, LessonStatus.Finished];
            foreach (var status in historicalStatuses)
            {
                var lesson = Lesson.Start(new UserId(101 + (int)status), "Algebra", "Theory", "Question");
                lesson.AddExplanation(LessonInteractionKind.Clarification, "Request", "Explanation");
                switch (status)
                {
                    case LessonStatus.Paused: lesson.Pause(); break;
                    case LessonStatus.Completed: lesson.Complete("Answer", "Feedback", true); break;
                    case LessonStatus.Finished: lesson.Finish(); break;
                }
                // Seed the historical schema without using mappings for newer lesson columns.
                await db.Database.ExecuteSqlInterpolatedAsync($"""
                    INSERT INTO learning_lessons ("Id", "UserId", "Topic", "Theory", "Question", "Answer", "Feedback", "IsCorrect", "Status")
                    VALUES ({lesson.Id}, {lesson.UserId.Value}, {lesson.Topic}, {lesson.Theory}, {lesson.Question}, {lesson.Answer}, {lesson.Feedback}, {lesson.IsCorrect}, {(int)lesson.Status})
                    """);
                await db.Database.ExecuteSqlInterpolatedAsync($"""
                    INSERT INTO learning_interactions ("LessonId", "Kind", "Request", "Explanation")
                    VALUES ({lesson.Id}, 0, 'Request', 'Explanation')
                    """);
            }
            await db.SaveChangesAsync();
            await db.Database.ExecuteSqlRawAsync("""
                UPDATE learning_lessons SET "ContextSummary" = 'Stored presentation from an older version'
                """);

            await db.Database.MigrateAsync();
            db.ChangeTracker.Clear();
            var lessons = await db.Set<Lesson>().Include(l => l.Interactions).ToListAsync();
            Assert.Equal(4, lessons.Count);
            Assert.Equal(4, lessons.Select(l => l.Status).Distinct().Count());
            Assert.All(lessons, lesson =>
            {
                Assert.Equal(new UserId(101 + (int)lesson.Status), lesson.UserId);
                Assert.Equal("Algebra", lesson.Topic);
                Assert.Equal("Theory", lesson.Theory);
                Assert.Equal("Question", lesson.Question);
                var interaction = Assert.Single(lesson.Interactions);
                Assert.Equal(lesson.Id, interaction.LessonId);
                Assert.Equal(LessonInteractionKind.Clarification, interaction.Kind);
                Assert.Equal("Request", interaction.Request);
                Assert.Equal("Explanation", interaction.Explanation);
            });
            var completed = Assert.Single(lessons, l => l.Status == LessonStatus.Completed);
            Assert.Equal("Answer", completed.Answer);
            Assert.Equal("Feedback", completed.Feedback);
            Assert.True(completed.IsCorrect);
            Assert.All(lessons.Where(l => l.Status != LessonStatus.Completed), lesson =>
            {
                Assert.Null(lesson.Answer);
                Assert.Null(lesson.Feedback);
                Assert.Null(lesson.IsCorrect);
            });

            await migrator.MigrateAsync(previousMigration);
            var contexts = await db.Database.SqlQueryRaw<string>("""
                SELECT "ContextSummary" AS "Value" FROM learning_lessons ORDER BY "Status"
                """).ToListAsync();
            Assert.Equal(new[]
            {
                "Topic: Algebra\nExpected action: Answer the current question.\nCurrent question: Question",
                "Topic: Algebra\nExpected action: Resume the lesson before answering.\nCurrent question: Question",
                "Topic: Algebra\nLesson ended. Start another lesson.\nCurrent question: Question",
                "Topic: Algebra\nLesson ended. Start another lesson.\nCurrent question: Question"
            }, contexts);
        }
        finally
        {
#pragma warning disable EF1003 // Same GUID-derived schema name.
            await admin.Database.ExecuteSqlRawAsync("DROP SCHEMA " + schema + " CASCADE");
#pragma warning restore EF1003
        }
    }

    [Fact]
    [Trait("Requires", "PostgreSQL via OWNDAY_TEST_POSTGRES_CONNECTION")]
    public async Task Migrate_ExistingLessons_BackfillsStatesWithoutLosingResults()
    {
        var connection = Environment.GetEnvironmentVariable("OWNDAY_TEST_POSTGRES_CONNECTION") ??
            throw new InvalidOperationException("OWNDAY_TEST_POSTGRES_CONNECTION is required.");
        var schema = "ownday_test_" + Guid.NewGuid().ToString("N");
        await using var admin = new OwnDayDbContext(new DbContextOptionsBuilder<OwnDayDbContext>().UseNpgsql(connection).Options);
#pragma warning disable EF1003 // Schema name is generated from a GUID.
        await admin.Database.ExecuteSqlRawAsync("CREATE SCHEMA " + schema);
#pragma warning restore EF1003
        try
        {
            using var pool = new PostgresTestPool(connection + ";Search Path=" + schema);
            var options = new DbContextOptionsBuilder<OwnDayDbContext>().UseNpgsql(pool.ConnectionString).Options;
            await using var db = new OwnDayDbContext(options);
            // This existing migration uses a short timestamp; resolve its name with EF's ID generator.
            var legacyName = db.GetService<IMigrationsIdGenerator>().GetName("202611050001_AddLearningLessons");
            await db.GetService<IMigrator>().MigrateAsync(legacyName);
            var user = new UserId(101);
            foreach (var completed in new[] { true, true, false })
            {
                var id = Guid.NewGuid();
                string? answer = completed ? "Answer" : null;
                string? feedback = completed ? "Feedback" : null;
                bool? correct = completed ? true : null;
                await db.Database.ExecuteSqlInterpolatedAsync($"""
                    INSERT INTO learning_lessons ("Id", "UserId", "Topic", "Theory", "Question", "Answer", "Feedback", "IsCorrect")
                    VALUES ({id}, {user.Value}, 'Algebra', 'Theory', 'Question', {answer}, {feedback}, {correct})
                    """);
            }
            await db.Database.MigrateAsync();
            var lessons = await db.Set<Lesson>().ToListAsync();
            Assert.Equal(2, lessons.Count(l => l.Status == LessonStatus.Completed && l.Answer == "Answer" && l.IsCorrect == true));
            var active = Assert.Single(lessons, l => l.Status == LessonStatus.AwaitingAnswer);
            Assert.Equal("Algebra", active.Topic);
            Assert.Equal("Theory", active.Theory);
            Assert.Equal("Question", active.Question);
            active.Finish();
            await db.SaveChangesAsync();
            db.Add(Lesson.Start(user, "Geometry", "Theory", "Next question"));
            await db.SaveChangesAsync();
            Assert.Equal(4, await db.Set<Lesson>().CountAsync());
        }
        finally
        {
#pragma warning disable EF1003 // Same GUID-derived schema name.
            await admin.Database.ExecuteSqlRawAsync("DROP SCHEMA " + schema + " CASCADE");
#pragma warning restore EF1003
        }
    }

    [Fact]
    [Trait("Requires", "PostgreSQL via OWNDAY_TEST_POSTGRES_CONNECTION")]
    public async Task Save_LessonAcrossContexts_PreservesQuestionAndResult()
    {
        var connection = Environment.GetEnvironmentVariable("OWNDAY_TEST_POSTGRES_CONNECTION")
            ?? throw new InvalidOperationException("OWNDAY_TEST_POSTGRES_CONNECTION is required.");
        var options = new DbContextOptionsBuilder<OwnDayDbContext>().UseNpgsql(connection).Options;
        var user = new UserId(Random.Shared.NextInt64(1, long.MaxValue));
        Guid id;
        await using (var db = new OwnDayDbContext(options))
        {
            await db.Database.MigrateAsync();
            var lesson = Lesson.Start(user, "Algebra", "Theory", "Question");
            id = lesson.Id;
            db.Add(lesson);
            await db.SaveChangesAsync();
        }
        await using (var db = new OwnDayDbContext(options))
        {
            var lesson = await db.Set<Lesson>().SingleAsync(l => l.Id == id);
            Assert.Equal("Question", lesson.Question);
            lesson.Complete("Answer", "Feedback", false);
            await db.SaveChangesAsync();
        }
        await using (var db = new OwnDayDbContext(options))
        {
            var lesson = await db.Set<Lesson>().SingleAsync(l => l.Id == id);
            Assert.Equal(user, lesson.UserId);
            Assert.Equal("Answer", lesson.Answer);
            Assert.Equal("Feedback", lesson.Feedback);
            Assert.False(lesson.IsCorrect);
            db.Remove(lesson);
            await db.SaveChangesAsync();
        }
    }
}
