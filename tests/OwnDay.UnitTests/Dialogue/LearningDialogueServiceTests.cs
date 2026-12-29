using System.Text.Json;
using OwnDay.Application.Dialogue;
using OwnDay.Domain;
using OwnDay.Domain.Dialogue;
using OwnDay.Domain.Learning;
using Xunit;

namespace OwnDay.UnitTests.Dialogue;

public sealed class LearningDialogueServiceTests
{
    private static readonly DateTimeOffset Now = new(2026, 11, 12, 12, 0, 0, TimeSpan.Zero);
    private static readonly string Stamp = new('A', 64);
    private static readonly UserId Owner = new(101);

    [Fact]
    public async Task Decide_GoldenDialogueCases_EnforcesExpectedActionsWithoutLearningMutation()
    {
        var json = await File.ReadAllTextAsync(Path.Combine(AppContext.BaseDirectory, "LearningGoldenDataset", "golden-v1.json"));
        var dataset = JsonSerializer.Deserialize<Dataset>(json, JsonSerializerOptions.Web)!;
        Assert.Equal("learning-dialogue-v1", dataset.Version);
        Assert.Equal(dataset.Scenarios.Length, dataset.Scenarios.Select(value => value.Id).Distinct().Count());
        foreach (var scenario in dataset.Scenarios)
        {
            var lesson = Lesson.Start(Owner, "English", "Read this", scenario.Question ?? "Write one sentence about a work email.");
            if (scenario.Status == "Paused") lesson.Pause();
            var store = new Store { Context = DialogueContext.Create(Owner, lesson, Now) };
            var resolver = new Resolver(scenario.Proposal is null ? LearningIntent.Ambiguous : Enum.Parse<LearningIntent>(scenario.Proposal));
            var turn = new DialogueTurn(Guid.NewGuid(), Owner, null, scenario.Input, lesson.Id, store.Context.PromptId, Now.AddSeconds(1), Now.AddSeconds(1));
            var result = await new LearningDialogueService(store, resolver).DecideAsync(turn, lesson, null, Stamp, default);
            Assert.True(result.Execute?.ToString() == scenario.Action, scenario.Id + ": unexpected action " + result.Execute);
            Assert.True(resolver.Calls == scenario.Calls, scenario.Id + ": unexpected classifier calls " + resolver.Calls);
            if (scenario.Pending is not null) Assert.Equal(scenario.Pending, result.Context.ExpectedResponse.ToString());
            else
            {
                Assert.Null(result.Context.PendingClarification);
                Assert.Null(result.Context.PendingConfirmation);
            }
            if (scenario.Allowed is not null) Assert.Equal(scenario.Allowed, result.Context.PendingClarification!.Allowed.Select(value => value.ToString()));
            Assert.Equal(scenario.Status == "Paused" ? LessonStatus.Paused : LessonStatus.AwaitingAnswer, lesson.Status);
            Assert.Null(lesson.Answer);
        }
    }

    [Fact]
    public async Task Decide_AnswerBeginningWithAnImperative_UsesExerciseContext()
    {
        var lesson = Lesson.Start(Owner, "Императив", "Теория", "Переведите на русский: explain the difference to a client.");
        var context = DialogueContext.Create(Owner, lesson, Now);
        var resolver = new Resolver(LearningIntent.Answer);
        const string answer = "Объясни разницу клиенту.";
        var result = await new LearningDialogueService(new Store { Context = context }, resolver)
            .DecideAsync(new(Guid.NewGuid(), Owner, null, answer, lesson.Id, context.PromptId, Now, Now), lesson, null, Stamp, default);

        Assert.Equal(DialogueOperationKind.Answer, result.Execute);
        Assert.Equal(answer, result.Arguments);
        Assert.Equal(1, resolver.Calls);
    }

    [Fact]
    public async Task Decide_AssessmentExplanationBeforeFinalAnswer_ShowsOnlyPublishedQuestion()
    {
        const string question = "Какая планета ближе всего к Солнцу?";
        var rubric = new ExerciseRubric(ExerciseRubric.QuestionScopedVersion, ExerciseEvidenceKind.Recognition,
            [new("planet", question)]);
        var lesson = Lesson.Start(Owner, "Планеты", "Порядок планет", question,
            content: new LearningContent(LearningContent.GeneratedExerciseId, "rubric-v2", LearningContentKind.StructuredExercise,
                "Порядок планет", question, question, rubric));
        lesson.ApplyRubricAssessment("Самая маленькая", "Уточните ответ",
            new([new("planet", RubricCriterionResult.Unclear, "Нужно назвать Меркурий.")]), Guid.NewGuid());
        var context = DialogueContext.Create(Owner, lesson, Now);
        var result = await new LearningDialogueService(new Store { Context = context }, new Resolver(LearningIntent.ExplainAssessment))
            .DecideAsync(new(Guid.NewGuid(), Owner, null, "Почему не засчитано?", lesson.Id, context.PromptId, Now, Now),
                lesson, null, Stamp, default);

        Assert.Null(result.Execute);
        Assert.Equal(DialogueReplyKind.ExerciseCriteria, result.Reply!.Kind);
        Assert.Equal(question, Assert.Single(result.Reply.Values!));
        Assert.Equal(AnswerAssistance.Independent, lesson.Assistance);
    }

    [Theory]
    [InlineData("Can we move on?", LearningIntent.Next, DialogueOperationKind.NextPractice, 1)]
    [InlineData("I am ready to pick up where I left off", LearningIntent.Resume, DialogueOperationKind.ResumePractice, 1)]
    [InlineData("давай", LearningIntent.Ambiguous, DialogueOperationKind.ResumePractice, 0)]
    public async Task Decide_NavigationBetweenExercises_UsesPracticeRules(string text, LearningIntent intent,
        DialogueOperationKind expected, int calls)
    {
        var context = DialogueContext.Create(Owner, null, Now);
        var program = new DialogueProgramSnapshot(Guid.NewGuid(), "Read emails", "English", 1,
            HasEnglishDiagnostic: true, PracticeStatus: LearningPracticeStatus.Paused);
        var resolver = new Resolver(intent);
        var result = await new LearningDialogueService(new Store { Context = context }, resolver)
            .DecideAsync(new(Guid.NewGuid(), Owner, null, text, null, context.PromptId, Now, Now, SourceOrder: 2),
                null, program, Stamp, default);

        Assert.Equal(expected, result.Execute);
        Assert.Equal(calls, resolver.Calls);
        Assert.Equal(2, context.ResponseAfterSourceOrder);
    }

    [Fact]
    public async Task Decide_ResolvedClarification_UsesOriginalInputWithoutCallingClassifierAgain()
    {
        var lesson = Lesson.Start(Owner, "English", "Theory", "Write a polite request.");
        var originalId = Guid.NewGuid();
        var context = DialogueContext.Create(Owner, lesson, Now);
        var originalPrompt = context.PromptId;
        context.OpenClarification(originalId, [DialogueOperationKind.Answer, DialogueOperationKind.Clarify], Stamp, Now);
        var store = new Store { Context = context, Original = new("Could you help me?", lesson.Id, originalPrompt) };
        var resolver = new Resolver(LearningIntent.Answer);
        var result = await new LearningDialogueService(store, resolver).DecideAsync(new(Guid.NewGuid(), Owner, null, "ответ",
            lesson.Id, context.PromptId, Now.AddSeconds(1), Now.AddSeconds(1)), lesson, null, Stamp, default);
        Assert.Equal(DialogueOperationKind.Answer, result.Execute);
        Assert.Equal("Could you help me?", result.Arguments);
        Assert.Equal(0, resolver.Calls);
    }

    [Fact]
    public async Task Decide_StalePromptOrInvalidProposal_DoesNotAuthorizeAnswer()
    {
        var lesson = Lesson.Start(Owner, "English", "Theory", "Question");
        var store = new Store { Context = DialogueContext.Create(Owner, lesson, Now) };
        var resolver = new Resolver((LearningIntent)999);
        var service = new LearningDialogueService(store, resolver);
        var turn = new DialogueTurn(Guid.NewGuid(), Owner, null, "Some response", lesson.Id, Guid.NewGuid(), Now, Now);
        Assert.Null((await service.DecideAsync(turn, lesson, null, Stamp, default)).Execute);
        Assert.Equal(0, resolver.Calls);
        var result = await service.DecideAsync(turn with { ReceiptPromptId = store.Context.PromptId }, lesson, null, Stamp, default);
        Assert.Null(result.Execute);
        Assert.NotNull(result.Context.PendingClarification);
        Assert.Equal(1, resolver.Calls);
    }

    [Theory]
    [InlineData("Продолжим", true)]
    [InlineData("Continue", true)]
    [InlineData("Продолжим", false)]
    [InlineData("Продолжим", true, LearningPracticeStatus.Running)]
    [InlineData("Продолжим", false, LearningPracticeStatus.Running)]
    public async Task Decide_ContinueDuringTheory_OpensOnlyTheBoundExercise(string input, bool bound,
        LearningPracticeStatus? practice = null)
    {
        var program = LearningProgram.Create(Owner, "Understand markets", "Beginner", null, "Markets",
            [new("roles", "Roles", [])], null);
        var lesson = Lesson.Start(Owner, "Roles", "Theory", "Who submits the order?");
        lesson.LinkToProgram(program, "roles");
        lesson.PresentTheoryFirst();
        var context = DialogueContext.Create(Owner, lesson, Now);
        var resolver = new Resolver(LearningIntent.Ambiguous);
        var snapshot = new DialogueProgramSnapshot(program.Id, program.Goal, program.Discipline, 1, PracticeStatus: practice);
        var turn = new DialogueTurn(Guid.NewGuid(), Owner, null, input, lesson.Id, bound ? context.PromptId : Guid.NewGuid(), Now, Now);

        var decision = await new LearningDialogueService(new Store { Context = context }, resolver)
            .DecideAsync(turn, lesson, snapshot, Stamp, default);

        Assert.Equal(bound ? DialogueOperationKind.Next : null, decision.Execute);
        Assert.True(lesson.ExercisePending);
        Assert.Equal(0, resolver.Calls);
    }

    [Theory]
    [InlineData("следущая тема", true, null, null, DialogueReplyKind.CurrentTopicInProgress)]
    [InlineData("next topic", false, null, DialogueOperationKind.Next, null)]
    [InlineData("дальше", false, LearningPracticeStatus.Completed, DialogueOperationKind.Next, null)]
    [InlineData("дальше", false, LearningPracticeStatus.Stopped, DialogueOperationKind.Next, null)]
    [InlineData("пропустить упражнение", true, null, null, DialogueReplyKind.ConfirmFinish)]
    [InlineData("skip exercise", true, null, null, DialogueReplyKind.NeedBinding, false)]
    public async Task Decide_RouteNavigation_RespectsAnOpenExerciseAndEndedPractice(string input, bool hasLesson,
        LearningPracticeStatus? practice, DialogueOperationKind? expected, DialogueReplyKind? reply, bool bound = true)
    {
        var lesson = hasLesson ? Lesson.Start(Owner, "Roles", "Theory", "Who submits the order?") : null;
        var context = DialogueContext.Create(Owner, lesson, Now);
        var resolver = new Resolver(LearningIntent.Ambiguous);
        var program = new DialogueProgramSnapshot(Guid.NewGuid(), "Understand markets", "Markets", 1, PracticeStatus: practice);
        var turn = new DialogueTurn(Guid.NewGuid(), Owner, null, input, lesson?.Id, bound ? context.PromptId : Guid.NewGuid(),
            Now, Now, SourceOrder: 2);

        var decision = await new LearningDialogueService(new Store { Context = context }, resolver)
            .DecideAsync(turn, lesson, program, Stamp, default);

        Assert.Equal(expected, decision.Execute);
        Assert.Equal(reply, decision.Reply?.Kind);
        Assert.Equal(0, resolver.Calls);
        Assert.Null(lesson?.Answer);
    }

    [Theory]
    [InlineData("дальше", null)]
    [InlineData("", DialogueOperationKind.Next)]
    [InlineData("Продолжим", null)]
    public async Task Decide_LateNavigationAfterFinishedPractice_LeavesRouteAtTheCompletedAnswer(string text, DialogueOperationKind? command)
    {
        var context = DialogueContext.Create(Owner, null, Now);
        context.AdvanceResponseBoundary(10);
        var program = new DialogueProgramSnapshot(Guid.NewGuid(), "Understand markets", "Markets", 1,
            PracticeStatus: LearningPracticeStatus.Completed);
        var resolver = new Resolver(LearningIntent.Next);
        var turn = new DialogueTurn(Guid.NewGuid(), Owner, command, text, null, context.PromptId, Now, Now, SourceOrder: 9);

        var decision = await new LearningDialogueService(new Store { Context = context }, resolver)
            .DecideAsync(turn, null, program, Stamp, default);

        Assert.Null(decision.Execute);
        Assert.Equal(DialogueReplyKind.NeedBinding, decision.Reply?.Kind);
        Assert.Equal(0, resolver.Calls);
    }

    [Theory]
    [InlineData("дальше", null, LearningPracticeStatus.Completed, false)]
    [InlineData("Продолжим", null, LearningPracticeStatus.Stopped, false)]
    [InlineData("", DialogueOperationKind.Next, LearningPracticeStatus.Completed, true)]
    [InlineData("дальше", null, null, true)]
    public async Task Decide_NavigationAfterPractice_SeparatesReturnFromStartingGoalAssessment(string text, DialogueOperationKind? command,
        LearningPracticeStatus? practice, bool startGoalAssessment)
    {
        var context = DialogueContext.Create(Owner, null, Now);
        var program = new DialogueProgramSnapshot(Guid.NewGuid(), "Understand markets", "Markets", 1, PracticeStatus: practice);
        var resolver = new Resolver(LearningIntent.Next);
        var turn = new DialogueTurn(Guid.NewGuid(), Owner, command, text, null, context.PromptId, Now, Now, SourceOrder: 2);

        var decision = await new LearningDialogueService(new Store { Context = context }, resolver)
            .DecideAsync(turn, null, program, Stamp, default);

        Assert.Equal(DialogueOperationKind.Next, decision.Execute);
        Assert.Equal(startGoalAssessment, decision.StartGoalAssessment);
        Assert.Equal(0, resolver.Calls);
    }

    [Theory]
    [InlineData(false, "next topic", null, DialogueOperationKind.CompleteDiagnostic, "skip")]
    [InlineData(true, "next topic", null, DialogueOperationKind.Diagnose, "start")]
    [InlineData(false, "дальше", null, DialogueOperationKind.CompleteDiagnostic, "skip")]
    [InlineData(true, "next", null, DialogueOperationKind.Diagnose, "start")]
    [InlineData(false, "", DialogueOperationKind.Next, DialogueOperationKind.CompleteDiagnostic, "skip")]
    [InlineData(true, "", DialogueOperationKind.Next, DialogueOperationKind.Diagnose, "start")]
    [InlineData(true, "давай", null, DialogueOperationKind.Diagnose, "давай")]
    public async Task Decide_NextDuringDiagnostic_UsesDiagnosticNavigation(bool english, string text, DialogueOperationKind? command,
        DialogueOperationKind expected, string arguments)
    {
        var context = DialogueContext.Create(Owner, null, Now);
        var program = new DialogueProgramSnapshot(Guid.NewGuid(), "Understand markets", "Markets", 1,
            HasEnglishDiagnostic: english, PendingDiagnosticQuestion: "How are prices determined?", HasSubjectDiagnostic: !english);
        var resolver = new Resolver(LearningIntent.Answer);
        var turn = new DialogueTurn(Guid.NewGuid(), Owner, command, text, null, context.PromptId, Now, Now, SourceOrder: 2);

        var decision = await new LearningDialogueService(new Store { Context = context }, resolver)
            .DecideAsync(turn, null, program, Stamp, default);

        Assert.Equal(expected, decision.Execute);
        Assert.Equal(arguments, decision.Arguments);
        Assert.Equal(0, resolver.Calls);
    }

    [Theory]
    [InlineData(true, DialogueReplyKind.DiagnosticQuestion)]
    [InlineData(false, DialogueReplyKind.DiagnosticOffer)]
    public async Task Decide_StartSubjectDiagnostic_RequiresTheCurrentOffer(bool bound, DialogueReplyKind expected)
    {
        const string goal = "Understand markets";
        const string question = "How are prices determined?";
        var program = LearningProgram.Create(Owner, goal, "Beginner", null, "Markets", [new("orders", "Orders", [])], question);
        var context = DialogueContext.Create(Owner, null, Now);
        context.BeginConsultation(Guid.NewGuid(), goal, Now, 1);
        context.RecordPracticalUse("Read quotes", Now, 2);
        context.RecordExperience("Beginner", Now, 3);
        context.CompleteConsultation(program, Now, 3);
        var snapshot = new DialogueProgramSnapshot(program.Id, goal, program.Discipline, 1,
            PendingDiagnosticQuestion: question, HasSubjectDiagnostic: true);
        var resolver = new Resolver(LearningIntent.Answer);
        var turn = new DialogueTurn(Guid.NewGuid(), Owner, null, "давай", null, bound ? context.PromptId : Guid.NewGuid(),
            Now, Now, SourceOrder: 4);

        var decision = await new LearningDialogueService(new Store { Context = context }, resolver)
            .DecideAsync(turn, null, snapshot, Stamp, default);

        Assert.Null(decision.Execute);
        Assert.Equal(expected, decision.Reply?.Kind);
        Assert.Equal(0, resolver.Calls);
    }

    [Theory]
    [InlineData("пауза", true)]
    [InlineData("продолжим", true)]
    [InlineData("stop", false)]
    [InlineData("continue", false)]
    public async Task Decide_OpenImperative_DistinguishesNavigationFromPossibleAnswers(string text, bool pending)
    {
        var lesson = Lesson.Start(Owner, "English", "Theory", "Translate the imperative into English.");
        var context = DialogueContext.Create(Owner, lesson, Now);
        if (pending)
            context.OpenClarification(Guid.NewGuid(), [DialogueOperationKind.Answer, DialogueOperationKind.Clarify], Stamp, Now);
        var resolver = new Resolver(LearningIntent.Answer);
        var result = await new LearningDialogueService(new Store { Context = context }, resolver).DecideAsync(
            new(Guid.NewGuid(), Owner, null, text, lesson.Id, context.PromptId, Now.AddSeconds(1), Now.AddSeconds(1)),
            lesson, null, Stamp, default);
        if (pending)
        {
            Assert.Null(context.PendingClarification);
            if (text == "пауза") Assert.Equal(DialogueOperationKind.Pause, result.Execute);
        }
        else
        {
            Assert.Null(result.Execute);
            Assert.Contains(DialogueOperationKind.Answer, context.PendingClarification!.Allowed);
        }
        Assert.Equal(0, resolver.Calls);
    }

    [Theory]
    [InlineData("не знаю", true)]
    [InlineData("I don't know", true)]
    [InlineData("объясни задание")]
    [InlineData("explain the task")]
    [InlineData("help")]
    [InlineData("пауза")]
    public async Task Decide_DiagnosticInput_DistinguishesUncertaintyFromHelp(string text, bool selfReport = false)
    {
        const string question = "What is an order?";
        var program = new DialogueProgramSnapshot(Guid.NewGuid(), "Markets", "Finance", 1,
            PendingDiagnosticQuestion: question, HasSubjectDiagnostic: true);
        var context = DialogueContext.Create(Owner, null, Now);
        context.BindDiagnosticQuestion(program.Id, question, Now, 1);
        var decision = await new LearningDialogueService(new Store { Context = context }, new Resolver(LearningIntent.Answer))
            .DecideAsync(new(Guid.NewGuid(), Owner, null, text, null, context.PromptId, Now, Now, SourceOrder: 2),
                null, program, Stamp, default);
        Assert.Equal(selfReport ? DialogueOperationKind.CompleteDiagnostic : (DialogueOperationKind?)null, decision.Execute);
        Assert.True(context.MatchesDiagnosticQuestion(program.Id, question));
    }

    [Fact]
    public async Task Decide_NewBoundAnswerDuringClarification_UsesExplicitReplacementOnly()
    {
        var lesson = Lesson.Start(Owner, "English", "Theory", "Write a polite request.");
        var context = DialogueContext.Create(Owner, lesson, Now);
        context.OpenClarification(Guid.NewGuid(), [DialogueOperationKind.Answer, DialogueOperationKind.Clarify], Stamp, Now, 1);
        var service = new LearningDialogueService(new Store { Context = context }, new Resolver(LearningIntent.Answer));
        var input = new DialogueTurn(Guid.NewGuid(), Owner, null, "Another request", lesson.Id, context.PromptId, Now, Now, SourceOrder: 2);
        Assert.Null((await service.DecideAsync(input, lesson, null, Stamp, default)).Execute);
        Assert.NotNull(context.PendingClarification);
        var replacement = await service.DecideAsync(input with { Command = DialogueOperationKind.Answer, SourceOrder = 3 },
            lesson, null, Stamp, default);
        Assert.Equal(DialogueOperationKind.Answer, replacement.Execute);
        Assert.Equal(input.Text, replacement.Arguments);
        Assert.Null(context.PendingClarification);
    }

    private sealed record Dataset(string Version, Scenario[] Scenarios);
    private sealed record Scenario(string Id, string Input, string? Question, string? Status, string? Proposal,
        string? Action, string? Pending, int Calls, string[]? Allowed);
    private sealed class Resolver(LearningIntent intent) : ILearningIntentResolver
    {
        public int Calls { get; private set; }
        public Task<LearningIntentProposal> ResolveAsync(LearningIntentInput input, CancellationToken token)
        { token.ThrowIfCancellationRequested(); Calls++; return Task.FromResult(new LearningIntentProposal(intent)); }
    }
    private sealed class Store : IDialogueStore
    {
        public DialogueContext? Context { get; set; }
        public DialogueOriginalInput? Original { get; init; }
        public Task<DialogueContext?> FindAsync(UserId user, CancellationToken token) => Task.FromResult(Context);
        public void Add(DialogueContext context) => Context = context;
        public Task<DialogueProgramSnapshot?> ReadProgramAsync(UserId user, CancellationToken token) => Task.FromResult<DialogueProgramSnapshot?>(null);
        public Task<DialogueProgramSnapshot?> ReadProgramByIdAsync(UserId user, Guid programId, CancellationToken token) => Task.FromResult<DialogueProgramSnapshot?>(null);
        public Task<IReadOnlyList<DialogueProgramReference>> ListProgramsAsync(UserId user, CancellationToken token) => Task.FromResult<IReadOnlyList<DialogueProgramReference>>([]);
        public Task<DialogueOriginalInput?> ReadOriginalAsync(UserId user, Guid requestId, CancellationToken token) => Task.FromResult(Original);
    }
}
