using Microsoft.EntityFrameworkCore;
using OwnDay.Application.Learning;
using OwnDay.Domain.Learning;
using OwnDay.Infrastructure.Persistence;
using Xunit;

namespace OwnDay.IntegrationTests.Telegram;

public sealed partial class PostgresLearningProviderTests
{
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Post_GoalThroughFinalApplication_PersistsIndependentEvidenceAcrossDisciplines(bool markets)
    {
        var goal = markets ? "Хочу разобраться в работе биржи на примере Московской биржи" : "I want to learn TypeScript";
        var purpose = markets ? "Хочу лучше понимать инструменты для самостоятельного инвестирования" : "Read typed API clients";
        var experience = markets ? "Начинаю с нуля" : "I develop C# services";
        var discipline = markets ? "Биржевая механика" : "TypeScript";
        var criterion = markets
            ? "Разобрать учебную сделку от выбора инструмента и заявки до расчётов, комиссий и рисков."
            : "Fix an unsafe union in a typed API client and explain how the caller handles both results.";
        CurriculumTopic[] topics = markets
            ? [new("entry", "Роли, инструменты, котировки и заявки", []), new("settlement", "Расчёты, комиссии и риски", ["entry"])]
            : [new("entry", "Union types", []), new("settlement", "Narrowing", ["entry"])];
        var probe = new Probe("")
        {
            Plan = request =>
            {
                Assert.Equal(goal, request.Goal);
                Assert.Contains(purpose, request.Experience);
                Assert.Contains(experience, request.Experience);
                return new(discipline, topics, null, Wording: new(false, criterion));
            },
            Generate = request =>
            {
                if (request.GoalAssessmentTopics is { } scope)
                {
                    Assert.Equal(criterion, request.Program!.GoalCriterion);
                    Assert.Equal(topics.Select(topic => topic.Title), scope);
                    return markets
                        ? QuestionScopedMaterial(ExerciseEvidenceKind.Application,
                            new("entry", "Для учебной покупки объясните роли, инструмент, котировку и условия заявки."),
                            new("settlement", "Опишите расчёты и укажите, как комиссии и риск меняют результат."))
                        : QuestionScopedMaterial(ExerciseEvidenceKind.Application,
                            new("shape", "Model an API result that can contain data or an error."),
                            new("narrow", "Show how the caller narrows the union safely."));
                }

                var first = request.Topic == topics[0].Title;
                var question = (markets, first) switch
                {
                    (true, true) => "Объясните, как поручение инвестора доходит до торгов.",
                    (true, false) => "Объясните, чем сделка отличается от расчётов.",
                    (false, true) => "Explain when a value has a union type.",
                    _ => "Explain how a discriminant narrows a union."
                };
                return QuestionScopedMaterial(ExerciseEvidenceKind.Understanding, new ExerciseCriterion("check", question));
            },
            Assessment = (lesson, _) => Grade(lesson, true)
        };
        using var host = ConsultationHost(probe);
        using var client = host.CreateClient();
        var resume = markets ? "Продолжим" : "Continue";
        string[] turns = [goal, purpose, experience, "/next", resume,
            markets ? "Брокер передаёт поручение инвестора на торги." : "A union lets the value be one of several types.",
            resume, markets ? "/answer На сделке согласуют условия, в расчётах исполняют обязательства."
                : "/answer A test of kind selects the compatible member.",
            "/next", markets
                ? "/answer Инвестор выбирает облигацию и цену. Брокер передаёт заявку, биржа сводит заявки. При расчётах переходят деньги и актив. Комиссии влияют на расходы, цена и кредитный риск влияют на результат."
                : "/answer Use a result union with success and error tags. Switch on the tag before reading data or showing the error."];
        for (var index = 0; index < turns.Length; index++)
            await SendEnglishAsync(client, index + 1, turns[index]);

        await using var saved = Open();
        var program = await saved.Set<LearningProgram>().SingleAsync();
        var curriculum = new EfCurriculumStore(saved);
        Assert.Equal(2, (await curriculum.CompletedTopicsAsync(_user, program.Id, 1, default)).Count);
        Assert.True((await curriculum.GoalAssessmentsAsync(_user, program.Id, 1, default)).Confirmed);
        Assert.Equal(3, await saved.Set<Lesson>().CountAsync());
        Assert.Equal(3, await saved.Set<LearningEvidence>().CountAsync());
        Assert.Equal(1, probe.KindCalls["plan"]);
        Assert.Equal(3, probe.KindCalls["generate"]);
        Assert.Equal(3, probe.KindCalls["assess"]);
    }

    [Fact]
    public async Task Post_FinalAssessmentWithRevealedChoiceFromReplacedRoute_KeepsTheActiveLesson()
    {
        Guid lessonId;
        await using (var seed = Open())
        {
            var program = LearningProgram.Create(_user, "Learn fractions", "Beginner", null, "Math",
                [new("fractions", "Fractions", [])], null, "Compare two unfamiliar fractions.");
            var credit = Lesson.Start(_user, "Fractions", "Theory", "Compare two fractions.");
            credit.LinkToProgram(program, "fractions");
            credit.Complete("An explanation", "Correct", true);
            Assert.True(program.ReviseGoal(1, new("Learn geometry", "Compare two shapes."),
                [new("shapes", "Shapes", [])], "Switch the learning goal."));
            var choice = ChoiceMaterial(ChoiceFormat.SingleChoice);
            var open = Lesson.Start(_user, "Shapes", choice.Theory, choice.Question);
            open.PublishChoice(choice.Choice!, reused: false);
            open.LinkToProgram(program, "shapes");
            open.RevealChoice("Published solution.");
            lessonId = open.Id;
            Assert.True(program.RestoreRoute(2, 1, "Restore the earlier route."));
            seed.AddRange(program, LearningContext.Create(program), credit, open);
            await seed.SaveChangesAsync();
        }

        var probe = new Probe("");
        using var host = ChoiceHost(probe, new());
        using var client = host.CreateClient();
        await SendChoiceTextAsync(client, 1, "/next");
        await DrainChoiceRequestsAsync(host.Services, 1);

        await using var saved = Open();
        Assert.Equal(lessonId, (await saved.Set<Lesson>().SingleAsync(item => item.Status == LessonStatus.AwaitingAnswer)).Id);
        Assert.False(await saved.Set<Lesson>().AnyAsync(item => item.GoalAssessmentRouteVersion != null));
        Assert.Contains("/learn_finish", (await LearningMessageAsync(1)).Text);
        Assert.Equal(0, probe.Calls);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Post_FinalAssessment_ConfirmsGoalOnlyForIndependentApplication(bool assisted)
    {
        const string goal = "Хочу понять исполнение заявок на бирже";
        const string criterion = "По новой паре заявок определить возможность сделки и объяснить роль брокера.";
        const string question = "Покупатель согласен на 100, продавец требует 102. Возможна ли сделка и как действует брокер?";
        Guid programId;
        await using (var seed = Open())
        {
            var program = LearningProgram.Create(_user, goal, "Начинаю", null, "Рынки",
                [new("roles", "Роли", []), new("orders", "Заявки", ["roles"])], null, criterion);
            seed.AddRange(program, LearningContext.Create(program));
            seed.Add(LearningPreference.Create(_user, LearningPreferenceKind.Depth, "brief", _now, program.Discipline));
            programId = program.Id;
            foreach (var topic in program.CurrentRoute.Topics)
            {
                var skill = Skill.Create(_user, topic.Title);
                var lesson = Lesson.Start(_user, topic.Title, "Теория", "Объясните изученный принцип.");
                lesson.LinkToProgram(program, topic.Code);
                lesson.LinkToSkill(skill);
                lesson.Complete("Самостоятельный ответ", "Верно", true);
                seed.AddRange(skill, lesson, LearningEvidence.FromAnswer(lesson, _now.AddDays(-1), "fixture"));
            }
            await seed.SaveChangesAsync();
        }

        var probe = new Probe("")
        {
            Generate = request =>
            {
                Assert.Equal(criterion, request.Program!.GoalCriterion);
                Assert.Equal("brief", request.Personalization?.ExplicitPreferences.Depth);
                Assert.NotNull(request.GoalAssessmentTopics);
                Assert.Equal(["Роли", "Заявки"], request.GoalAssessmentTopics);
                Assert.Equal(ExerciseEvidenceKind.Application, request.PracticeEvidenceKind);
                Assert.Null(request.PreferredChoice);
                var nextQuestion = request.PreviousQuestions is null ? question
                    : "Покупатель предлагает 105, продавец просит 100. Что может произойти с их заявками?";
                return QuestionScopedMaterial(ExerciseEvidenceKind.Application, new ExerciseCriterion("case", nextQuestion));
            },
            Assessment = (_, _) => new("Объяснили условия сделки и роль брокера.", true)
            {
                Rubric = new([new("case", RubricCriterionResult.Met, "Указаны условия сделки и роль посредника.")])
            }
        };
        using (var host = ChoiceHost(probe, new()))
        using (var client = host.CreateClient())
        {
            await SendChoiceTextAsync(client, 1, "/next");
            await DrainChoiceRequestsAsync(host.Services, 1);
        }
        using (var host = ChoiceHost(probe, new()))
        using (var client = host.CreateClient())
        {
            var update = 2;
            if (assisted)
            {
                await SendChoiceTextAsync(client, update++, "/learn_solution");
                await DrainChoiceRequestsAsync(host.Services, 1);
            }
            const string answer = "/answer Сделка пока невозможна. Брокер передаёт поручение клиента.";
            await SendChoiceTextAsync(client, update, answer);
            await DrainChoiceRequestsAsync(host.Services, 1);
            await SendChoiceTextAsync(client, update++, answer);
            await DrainChoiceRequestsAsync(host.Services, 0);
            var reply = (await LearningMessageAsync(update - 1)).Text;
            Assert.Contains(assisted ? "Цель пока не подтверждена." : "Практическая цель подтверждена.", reply);
            await SendChoiceTextAsync(client, update, "/next");
            await DrainChoiceRequestsAsync(host.Services, 1);
        }

        await using var saved = Open();
        var completed = await saved.Set<Lesson>().SingleAsync(lesson =>
            lesson.GoalAssessmentRouteVersion != null && lesson.Status == LessonStatus.Completed);
        Assert.Equal(programId, completed.PracticeProgramId);
        Assert.Null(completed.ProgramId);
        Assert.Equal(1, completed.GoalAssessmentRouteVersion);
        Assert.Equal(assisted ? AnswerAssistance.Assisted : AnswerAssistance.Independent,
            (await saved.Set<LearningEvidence>().SingleAsync(item => item.LessonId == completed.Id)).Assistance);
        Assert.Equal(assisted ? 2 : 1, await saved.Set<Lesson>().CountAsync(lesson => lesson.GoalAssessmentRouteVersion != null));
        var goalHistory = await new EfCurriculumStore(saved).GoalAssessmentsAsync(_user, programId, 1, default);
        Assert.Equal(assisted ? 2 : 1, goalHistory.LatestAttempt);
        Assert.Equal(!assisted, goalHistory.Confirmed);
        var skillId = completed.SkillId!.Value;
        var generalKnowledge = new EfKnowledgeStore(saved);
        Assert.Null(await generalKnowledge.FindAsync(_user, skillId, default));
        Assert.DoesNotContain(await generalKnowledge.ListAsync(_user, 0, 10, default), skill => skill.Id == skillId);
        var latestAssessment = await new EfAssessmentReviewStore(saved).FindLatestAsync(_user, programId, default);
        Assert.Equal(completed.Id, latestAssessment?.Lesson.Id);
        var latestPracticeSource = await new EfLessonStore(saved).FindLatestAssessedAsync(_user, programId, default);
        Assert.NotNull(latestPracticeSource);
        Assert.Null(latestPracticeSource.GoalAssessmentRouteVersion);
        Assert.False(await saved.Set<ReviewSchedule>().AnyAsync(item => item.SkillId == completed.SkillId));
        Assert.Single(probe.AssessedAnswers);
        Assert.False(saved.Database.HasPendingModelChanges());
    }
}
