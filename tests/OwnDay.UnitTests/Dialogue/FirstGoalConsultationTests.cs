using OwnDay.Application.Dialogue;
using OwnDay.Application.Learning;
using OwnDay.Domain;
using OwnDay.Domain.Dialogue;
using OwnDay.Domain.Learning;
using Xunit;

namespace OwnDay.UnitTests.Dialogue;

public sealed class FirstGoalConsultationTests
{
    private static readonly UserId Owner = new(101);
    private static readonly DateTimeOffset Now = DateTimeOffset.UnixEpoch;

    [Fact]
    public async Task DecideAsync_PurposeBeginsWithWant_RecordsItAndAsksOnlyAboutExperience()
    {
        var context = DialogueContext.Create(Owner, null, Now);
        const string goal = "Хочу разобраться в работе биржи";
        const string purpose = "Хочу лучше понимать инструменты для самостоятельного инвестирования";
        context.BeginConsultation(Guid.NewGuid(), goal, Now, 1, practicalUseDefinesCriterion: true);

        var decision = await FirstGoalConsultation.DecideAsync(context,
            Turn() with { Text = purpose, ReceiptPromptId = context.PromptId }, new UnexpectedResolver(), default);

        Assert.Equal(DialogueReplyKind.AskExperience, decision.Reply?.Kind);
        Assert.Equal(goal, context.Consultation!.OriginalGoal);
        Assert.Equal(purpose, context.Consultation.PracticalUse);
    }

    [Theory]
    [InlineData("I want to learn TypeScript so I can read frontend code", "read frontend code", null)]
    [InlineData("I want to learn TypeScript\nApplication: Read frontend code\nExperience: C# developer", "Read frontend code", "C# developer")]
    [InlineData("I want to learn TypeScript\nApplication: Read frontend code", "Read frontend code", null)]
    [InlineData("I want to learn TypeScript so I can read frontend code\nExperience: C# developer", "read frontend code", "C# developer")]
    public async Task DecideAsync_GoalAlreadyContainsDetails_ResumesFromTheFirstMissingField(string goal, string purpose, string? experience)
    {
        var context = DialogueContext.Create(Owner, null, Now);

        var decision = await FirstGoalConsultation.DecideAsync(context,
            Turn() with { Text = goal }, new UnexpectedResolver(), default);

        Assert.Equal(goal, context.Consultation!.OriginalGoal);
        Assert.Equal(purpose, context.Consultation.PracticalUse);
        Assert.Equal(experience, context.Consultation.Experience);
        if (experience is null) Assert.Equal(DialogueReplyKind.AskExperience, decision.Reply?.Kind);
        else Assert.Equal(purpose, decision.Creation?.PracticalUse);
    }

    [Fact]
    public async Task DecideAsync_ExperienceBeforePurpose_AsksOnlyForTheMissingPurpose()
    {
        var context = DialogueContext.Create(Owner, null, Now);
        var resolver = new UnexpectedResolver();
        var first = await FirstGoalConsultation.DecideAsync(context, Turn() with
        {
            Text = "I want to learn TypeScript\nExperience: C# developer",
            SourceOrder = 1
        }, resolver, default);
        Assert.Equal(DialogueReplyKind.AskPracticalUse, first.Reply?.Kind);

        var second = await FirstGoalConsultation.DecideAsync(context,
            Turn() with { Text = "Read API clients", ReceiptPromptId = context.PromptId }, resolver, default);

        Assert.Equal("Read API clients", second.Creation?.PracticalUse);
        Assert.Contains("C# developer", second.Creation?.Experience);
    }

    [Fact]
    public void CompleteCreation_ProviderFails_PreservesOriginalDetailsAndRequiresExplicitRetry()
    {
        var context = Draft();
        var result = FirstGoalConsultation.CompleteCreation(context, new CurriculumResult.ProviderUnavailable(), Turn());
        Assert.Equal("Хочу читать письма", context.Consultation!.OriginalGoal);
        Assert.Equal("Рабочая переписка", context.Consultation.PracticalUse);
        Assert.Equal("Понимаю отдельные слова", context.Consultation.Experience);
        Assert.Null(context.Consultation.CreatedProgramId);
        Assert.Equal(DialoguePhase.Consultation, context.Phase);
        Assert.Equal(DialogueReplyKind.ConsultationRetry, result.Reply!.Kind);
        Assert.Null(result.Creation);
    }

    [Fact]
    public void CompleteCreation_MatchingProgram_OffersDiagnosticWithoutStartingLessonOrChangingGoal()
    {
        var context = Draft();
        var program = LearningProgram.Create(Owner, context.Consultation!.OriginalGoal, "Reported context", null,
            "English", [new("root", "Read a request", [])], null);
        var result = FirstGoalConsultation.CompleteCreation(context, new CurriculumResult.Program(program), Turn());
        Assert.Equal(program.Id, context.Consultation.CreatedProgramId);
        Assert.Equal(DialoguePhase.DiagnosticOffer, context.Phase);
        Assert.Equal(DialogueExpectedResponse.DiagnosticChoice, context.ExpectedResponse);
        Assert.Equal(DialogueReplyKind.FirstProgramReady, result.Reply!.Kind);
        Assert.Null(context.TargetLessonId);
        Assert.Equal("Хочу читать письма", program.Goal);
        Assert.Null(result.Execute);
    }

    private static DialogueContext Draft()
    {
        var context = DialogueContext.Create(Owner, null, Now);
        context.BeginConsultation(Guid.NewGuid(), "Хочу читать письма", Now, 1);
        context.RecordPracticalUse("Рабочая переписка", Now, 2);
        context.RecordExperience("Понимаю отдельные слова", Now, 3);
        return context;
    }
    private static DialogueTurn Turn() => new(Guid.NewGuid(), Owner, null, "Понимаю отдельные слова", null, null, Now, Now, SourceOrder: 3);

    private sealed class UnexpectedResolver : ILearningIntentResolver
    {
        public Task<LearningIntentProposal> ResolveAsync(LearningIntentInput input, CancellationToken token) =>
            throw new InvalidOperationException("Explicit consultation input must not require classification.");
    }
}
