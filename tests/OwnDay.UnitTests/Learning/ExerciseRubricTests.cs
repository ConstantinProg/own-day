using OwnDay.Domain;
using OwnDay.Domain.Learning;
using OwnDay.Application.Learning;
using Xunit;

namespace OwnDay.UnitTests.Learning;

public sealed class ExerciseRubricTests
{
    [Theory]
    [InlineData("Compute the total.", false)]
    [InlineData("Compute  the total.", false)]
    [InlineData("Explain your method.", true)]
    public void LinkGoalAssessment_ApplicationTasks_RequiresDistinctPublishedWork(string second, bool valid)
    {
        var user = new UserId(5);
        var program = LearningProgram.Create(user, "Apply addition", "Basic", null, "Math",
            [new("sum", "Sums", [])], null, "Compute and explain a total");
        var rubric = new ExerciseRubric(ExerciseRubric.QuestionScopedVersion, ExerciseEvidenceKind.Application,
            [new("sum", "Compute the total."), new("method", second)]);
        Lesson Create()
        {
            var content = new LearningContent("sum", "rubric-v2", LearningContentKind.StructuredExercise,
                "Sums", "Add", "Check the tasks", rubric);
            var lesson = Lesson.Start(user, "Final", "Two items cost 3 and 5.", rubric.QuestionText(), content: content);
            lesson.LinkGoalAssessment(program, new HashSet<string> { "sum" }, 1);
            return lesson;
        }
        if (valid) Assert.Equal(program.CurrentRoute.Version, Create().GoalAssessmentRouteVersion);
        else Assert.Throws<ArgumentException>(() => Create());
    }

    [Fact]
    public void Start_QuestionContainsAnUnassessedPrefix_RejectsTheExercise()
    {
        const string task = "Объясните, как проходит клиринг.";
        var content = new LearningContent("market", "rubric-v2", LearningContentKind.StructuredExercise,
            "Клиринг", task, task, new(ExerciseRubric.QuestionScopedVersion, ExerciseEvidenceKind.Understanding, [new("clearing", task)]));

        Assert.Throws<ArgumentException>(() => Lesson.Start(new UserId(1), "Биржа", "Контекст сделки.",
            "Кто передаёт поручение?\n\n" + task, content: content));
    }

    [Fact]
    public void ApplyRubricAssessment_RepeatedWrongAnswers_BoundsHelpAndRetainsTheOriginalAttempts()
    {
        var lesson = Lesson.Start(new UserId(1), "Types", "Theory", "Compare these types.",
            content: Content(ExerciseEvidenceKind.Understanding));
        var incorrect = new RubricAssessment([new("meaning", RubricCriterionResult.NotMet, "A required relation is missing.")]);
        var operation = Guid.NewGuid();
        lesson.ApplyRubricAssessment("first wrong answer", "Feedback", incorrect, operation, new(ExerciseCorrectionKind.Example, "Try a smaller example."));
        lesson.ApplyRubricAssessment("second wrong answer", "Feedback", incorrect, Guid.NewGuid());

        Assert.Equal(LessonStatus.AwaitingAnswer, lesson.Status);
        Assert.Equal(AnswerAssistance.Assisted, lesson.Assistance);
        Assert.False(lesson.CanOfferMoreHelp);
        Assert.Equal(2, lesson.CorrectionCount);
        Assert.Equal(operation, lesson.RubricEvaluation!.Corrections[0].OperationId);
        Assert.Throws<InvalidOperationException>(() => lesson.AddExplanation(LessonInteractionKind.Clarification, "Hint", "Help"));

        lesson.ApplyRubricAssessment("third wrong answer", "Feedback", incorrect, Guid.NewGuid());
        Assert.Equal(LessonStatus.Completed, lesson.Status);
        Assert.False(lesson.IsCorrect);
        Assert.Equal("first wrong answer", lesson.RubricEvaluation!.Corrections[0].Answer);
        Assert.Equal("third wrong answer", lesson.Answer);
    }

    [Fact]
    public void AddExplanation_ConceptHelpWhilePaused_PreservesOpenQuestionHintBudget()
    {
        var lesson = Lesson.Start(new UserId(1), "Types", "Theory", "Compare these types.",
            content: Content(ExerciseEvidenceKind.Understanding));
        lesson.Pause();
        lesson.AddExplanation(LessonInteractionKind.ConceptExplanation, "Explain the principle", "Concept explanation");
        lesson.AddExplanation(LessonInteractionKind.ConceptExplanation, "Give an example", "Concept example");
        lesson.Resume();

        Assert.Equal(AnswerAssistance.Assisted, lesson.Assistance);
        Assert.True(lesson.CanOfferMoreHelp);
        lesson.AddExplanation(LessonInteractionKind.Clarification, "First hint", "First clue");
        Assert.True(lesson.CanOfferMoreHelp);
        lesson.AddExplanation(LessonInteractionKind.Clarification, "Second hint", "Second clue");
        Assert.False(lesson.CanOfferMoreHelp);
    }

    [Fact]
    public void ApplyRubricAssessment_UnclearThenUnclear_PreservesBothResponsesWithoutCredit()
    {
        var owner = new UserId(1);
        var lesson = Lesson.Start(owner, "Unions", "Theory", "Compare these types.", content: Content(ExerciseEvidenceKind.Understanding));
        var operation = Guid.NewGuid();
        var followUpOperation = Guid.NewGuid();
        var unknown = new RubricAssessment([new("meaning", RubricCriterionResult.Unclear, "The relation is unclear.")]);
        Assert.Throws<ArgumentException>(() => lesson.ApplyRubricAssessment("first", "Feedback",
            new([new("different", RubricCriterionResult.Met, "Wrong rubric")]), operation));
        Assert.Null(lesson.RubricEvaluation);

        lesson.ApplyRubricAssessment("first", "Feedback", unknown, operation);
        Assert.Equal(LessonStatus.AwaitingAnswer, lesson.Status);
        Assert.NotEqual(lesson.Question, lesson.ResponseQuestion);
        Assert.Null(lesson.IsCorrect);
        lesson.ApplyRubricAssessment("follow-up", "Still unclear.", unknown, followUpOperation);

        Assert.Equal(LessonStatus.Completed, lesson.Status);
        Assert.Equal(AnswerAssessmentStatus.Inconclusive, lesson.AssessmentStatus);
        Assert.Equal("first", lesson.RubricEvaluation!.InitialAnswer);
        Assert.Equal("follow-up", lesson.RubricEvaluation.ClarificationAnswer);
        Assert.Equal(operation, lesson.RubricEvaluation.InitialOperationId);
        Assert.Equal(followUpOperation, lesson.RubricEvaluation.OperationId);
        Assert.Equal("follow-up", lesson.Answer);
        Assert.False(lesson.IsCorrect);
    }

    [Fact]
    public void ApplyRubricAssessment_ClarificationContradictsFirstReply_RetainsBothMarksWithoutCredit()
    {
        var rubric = new ExerciseRubric(ExerciseRubric.QuestionScopedVersion, ExerciseEvidenceKind.Understanding,
            [new("source", "Identify the data source."), new("target", "Identify where the data goes.")]);
        var content = new LearningContent(LearningContent.GeneratedExerciseId, "rubric-v2", LearningContentKind.StructuredExercise,
            "Data flow", rubric.QuestionText(), rubric.QuestionText(), rubric);
        var lesson = Lesson.Start(new UserId(1), "Data flow", "Theory", rubric.QuestionText(), content: content);
        var first = new RubricAssessment([new("source", RubricCriterionResult.Met, "The source was identified."),
            new("target", RubricCriterionResult.Unclear, "No target was specified.")]);
        var contradicted = new RubricAssessment([new("source", RubricCriterionResult.NotMet, "The supplement names a different source."),
            new("target", RubricCriterionResult.Met, "The target is now identified.")]);

        lesson.ApplyRubricAssessment("Data comes from the cache.", "Identify the destination.", first, Guid.NewGuid());
        Assert.Equal(AnswerAssistance.Independent, lesson.Assistance);
        lesson.ApplyRubricAssessment("It comes from the file and goes to the client.", "Check the source again.", contradicted, Guid.NewGuid());

        var evaluation = Assert.IsType<LessonRubricEvaluation>(lesson.RubricEvaluation);
        Assert.Equal(first, evaluation.InitialAssessment);
        Assert.Equal(contradicted, evaluation.Assessment);
        Assert.Equal("It comes from the file and goes to the client.", evaluation.ClarificationAnswer);
        Assert.Equal("Data comes from the cache.", evaluation.ClarificationContextAnswer);
        Assert.Equal(AnswerAssistance.Assisted, lesson.Assistance);
        Assert.Equal(LessonStatus.AwaitingAnswer, lesson.Status);
        Assert.Null(lesson.IsCorrect);
        Assert.Equal("Identify the data source.", lesson.ResponseQuestion);

        var correction = new RubricAssessment([new("source", RubricCriterionResult.Met, "The source was corrected."),
            new("target", RubricCriterionResult.Met, "The supplement still establishes the target.")]);
        lesson.ApplyRubricAssessment("I meant the cache.", "Correct.", correction, Guid.NewGuid());

        Assert.True(lesson.IsCorrect);
        Assert.True(lesson.RubricEvaluation!.FinalThroughClarification);
        Assert.Equal("It comes from the file and goes to the client.", lesson.RubricEvaluation.ClarificationAnswer);
        Assert.Equal("I meant the cache.", lesson.Answer);
    }

    [Fact]
    public void Evaluate_IndependentEvidence_RequiresDistinctUnderstandingAppliedWorkAndDelayedReview()
    {
        var skill = Skill.Create(new UserId(1), "Types");
        var start = DateTimeOffset.UnixEpoch;
        var first = Record(skill, "Question one", "Answer one", ExerciseEvidenceKind.Understanding, start);
        var repeated = Record(skill, " question  one ", "Another answer", ExerciseEvidenceKind.Understanding, start.AddMinutes(1));
        var repeatedAnswer = Record(skill, "Question two", " Answer   one ", ExerciseEvidenceKind.Understanding, start.AddMinutes(2));
        var second = Record(skill, "Question two", "Answer two", ExerciseEvidenceKind.Understanding, start.AddMinutes(3));
        var assisted = Record(skill, "Apply", "Application", ExerciseEvidenceKind.Application, start.AddMinutes(4), assisted: true);
        var application = Record(skill, "Apply independently", "Independent application", ExerciseEvidenceKind.Application, start.AddMinutes(5));
        var immediate = Record(skill, "Review now", "Immediate retrieval", ExerciseEvidenceKind.Retrieval, start.AddHours(23));
        var delayed = Record(skill, "Review later", "Delayed retrieval", ExerciseEvidenceKind.Retrieval, start.AddDays(2));

        Assert.Equal(SkillMastery.Developing, LearnerSkillState.Evaluate([first]).Mastery);
        Assert.False(LearnerSkillState.Evaluate([first, repeated, repeatedAnswer]).EvidenceSummary!.Understanding);
        Assert.False(LearnerSkillState.Evaluate([first, second, assisted]).EvidenceSummary!.Application);
        Assert.False(LearnerSkillState.Evaluate([first, second, application, immediate]).EvidenceSummary!.Retention);
        Assert.Equal(SkillMastery.Demonstrated, LearnerSkillState.Evaluate([first, second, application, delayed]).Mastery);
    }

    [Fact]
    public void Evaluate_RecognitionAndDelayedPractice_StillRequiresIndependentExplanations()
    {
        var skill = Skill.Create(new UserId(1), "Market roles");
        var start = DateTimeOffset.UnixEpoch;
        var identification = Record(skill, "Name the intermediary", "A broker", ExerciseEvidenceKind.Recognition, start);
        var recognition = Record(skill, "Name the venue", "The exchange", ExerciseEvidenceKind.Recognition, start.AddMinutes(5));
        var application = Record(skill, "Apply market roles", "The broker routes the client's order.", ExerciseEvidenceKind.Application, start.AddMinutes(10));
        var review = Record(skill, "Delayed check", "The venue matches eligible orders.", ExerciseEvidenceKind.Retrieval, start.AddDays(2));

        var state = LearnerSkillState.Evaluate([identification, recognition, application, review]);

        Assert.Equal(new MasteryEvidenceSummary(false, true, true), state.EvidenceSummary);
        Assert.Equal(SkillMastery.Developing, state.Mastery);
    }

    [Fact]
    public void Review_DisagreementThenAgreement_ChangesOnlyTheEffectiveGrade()
    {
        var owner = new UserId(1);
        var skill = Skill.Create(owner, "Types");
        var lesson = Lesson.Start(owner, "Types", "Theory", "Compare these types.",
            content: Content(ExerciseEvidenceKind.Understanding));
        var unclear = new RubricAssessment([new("meaning", RubricCriterionResult.Unclear, "More detail is needed.")]);
        lesson.LinkToSkill(skill);
        lesson.ApplyRubricAssessment("First reply", "Feedback", unclear, Guid.NewGuid());
        lesson.ApplyRubricAssessment("Follow-up", "Feedback", unclear, Guid.NewGuid());
        var at = DateTimeOffset.UnixEpoch;
        var evidence = LearningEvidence.FromAnswer(lesson, at, "test");
        var pass = new RubricReviewCheck(new([new("meaning", RubricCriterionResult.Met, "Criterion met.")]), "Basis", "test");
        var fail = new RubricReviewCheck(new([new("meaning", RubricCriterionResult.NotMet, "Criterion missing.")]), "Basis", "test");

        Assert.True(evidence.NeedsIndependentCheck(pass));
        var unresolved = evidence.Review(0, Guid.NewGuid(), "First argument", at, pass, fail);
        Assert.Equal(AssessmentReviewOutcome.Unresolved, unresolved.Outcome);
        Assert.Equal(AnswerAssessmentStatus.Inconclusive, evidence.EffectiveAssessmentStatus);
        Assert.False(evidence.CanReview(0, "Different argument"));

        var changed = evidence.Review(1, Guid.NewGuid(), "New evidence argument", at, pass, pass);
        Assert.Equal(AssessmentReviewOutcome.Changed, changed.Outcome);
        Assert.True(evidence.EffectiveCorrect);
        Assert.False(evidence.AssessedCorrect);
        Assert.Equal(AnswerAssessmentStatus.Inconclusive, evidence.AssessmentStatus);
        Assert.Equal(2, evidence.ReviewHistory!.Revisions.Length);
    }

    [Theory]
    [InlineData(2, false, false)]
    [InlineData(2, true, true)]
    [InlineData(5, false, true)]
    [InlineData(31, false, true)]
    public void SharedContext_IndependentEvidenceAndFreshness_ControlVerification(int days, bool conflicting, bool verify)
    {
        var owner = new UserId(1);
        var skill = Skill.Create(owner, "Printed comparison");
        var program = LearningProgram.Create(owner, "Interpret test results", "Beginner", null, "Testing",
            [new("comparison", "Compare values", [])], null);
        var now = DateTimeOffset.UnixEpoch.AddDays(90);
        var reviewAt = now.AddDays(-days);
        LearningEvidence[] evidence =
        [
            Record(skill, "First understanding", "First reasoning", ExerciseEvidenceKind.Understanding, reviewAt.AddDays(-3)),
            Record(skill, "Second understanding", "Second reasoning", ExerciseEvidenceKind.Understanding, reviewAt.AddDays(-2)),
            Record(skill, "Applied understanding", "Applied reasoning", ExerciseEvidenceKind.Application, reviewAt.AddDays(-1)),
            Record(skill, "Delayed check", "Retrieval reasoning", ExerciseEvidenceKind.Retrieval, reviewAt)
        ];
        if (conflicting) evidence = [.. evidence, ReviewScheduleTests.Answer(skill, reviewAt.AddHours(1), false)];
        if (days == 31) evidence = [.. evidence,
            Record(skill, "Delayed check", "Repeated practice", ExerciseEvidenceKind.Retrieval, now.AddDays(-1))];
        var schedule = ReviewSchedule.FromAnswer(evidence[0]);
        foreach (var item in evidence.Skip(1)) schedule.Record(item);
        var status = new SkillStatus(skill, LearnerSkillState.Evaluate(evidence), evidence) { Review = schedule };
        var link = ProgramSkillLink.Confirm(program, "comparison", skill, "The same comparison rule applies", now);

        var context = new KnowledgeService(new KnowledgeStore(), new TransferClock(now)).SharedContext(status, link);

        Assert.Equal(verify, context.NeedsVerification);
        Assert.Equal(verify ? SkillMastery.Unknown : SkillMastery.Demonstrated, context.State.Mastery);
        Assert.Equal(link.Reason, context.IdentityBasis);
    }

    private sealed class TransferClock(DateTimeOffset now) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => now;
    }

    private static LearningContent Content(ExerciseEvidenceKind kind) => new("types", "rubric-v1", LearningContentKind.StructuredExercise,
        "Understand type relations", "Describe the relation", "All published criteria must be met.",
        new(1, kind, [new("meaning", "Describe the type relation in your own words.")]));

    [Fact]
    public void Evaluate_FreshIndependentWorkAfterErrors_RecoversUntilAnotherError()
    {
        var skill = Skill.Create(new UserId(1), "Types");
        var at = DateTimeOffset.UnixEpoch;
        LearningEvidence Error(int day)
        {
            var lesson = Lesson.Start(skill.UserId, skill.Title, "Theory", $"Failed {day}");
            lesson.LinkToSkill(skill);
            lesson.Complete("Wrong", "Feedback", false);
            return LearningEvidence.FromAnswer(lesson, at.AddDays(day), "test");
        }
        LearningEvidence[] work = [Error(0), Error(1),
            Record(skill, "Explain", "First", ExerciseEvidenceKind.Understanding, at.AddDays(2)),
            Record(skill, "Compare", "Second", ExerciseEvidenceKind.Understanding, at.AddDays(3)),
            Record(skill, "Apply", "Third", ExerciseEvidenceKind.Application, at.AddDays(4)),
            Record(skill, "Recall", "Fourth", ExerciseEvidenceKind.Retrieval, at.AddDays(5))];

        Assert.True(LearnerSkillState.Evaluate(work.Take(2)).RepeatedDifficulty);
        Assert.NotEqual(SkillMastery.Demonstrated, LearnerSkillState.Evaluate(work.Take(5)).Mastery);
        var recovered = LearnerSkillState.Evaluate(work);
        Assert.Equal(SkillMastery.Demonstrated, recovered.Mastery);
        Assert.False(recovered.RepeatedDifficulty);
        Assert.Equal(2, recovered.NegativeAssessments);
        Assert.Equal(recovered, LearnerSkillState.Evaluate(work.Reverse().Append(work[0])));
        var setback = LearnerSkillState.Evaluate(work.Append(Error(6)));
        Assert.Equal(SkillMastery.Conflicting, setback.Mastery);
        Assert.False(setback.RepeatedDifficulty);
        Assert.True(LearnerSkillState.Evaluate(work.Append(Error(6)).Append(Error(7))).RepeatedDifficulty);
    }

    private static LearningEvidence Record(Skill skill, string question, string answer, ExerciseEvidenceKind kind,
        DateTimeOffset at, bool assisted = false)
    {
        var lesson = Lesson.Start(skill.UserId, skill.Title, "Theory", question, content: Content(kind));
        lesson.LinkToSkill(skill);
        if (kind == ExerciseEvidenceKind.Retrieval) lesson.MarkAsReview();
        if (assisted) lesson.AddExplanation(LessonInteractionKind.Clarification, "Help", "Explanation");
        lesson.ApplyRubricAssessment(answer, "Feedback", new([new("meaning", RubricCriterionResult.Met, "Explained")]), Guid.NewGuid());
        return LearningEvidence.FromAnswer(lesson, at, "test");
    }
}
