using OwnDay.Domain;
using OwnDay.Domain.Learning;

namespace OwnDay.Application.Learning;

public interface IKnowledgeStore
{
    Task<IReadOnlyDictionary<string, SkillStatus>> TopicStatusesAsync(LearningProgram program, CancellationToken token);
    Task<Skill?> FindAsync(UserId user, Guid skillId, CancellationToken token);
    Task<Skill?> FindTopicAsync(UserId user, Guid programId, int version, string topicCode, CancellationToken token);
    Task<IReadOnlyList<Skill>> ListAsync(UserId user, int offset, int limit, CancellationToken token);
    Task<IReadOnlyList<LearningEvidence>> EvidenceAsync(UserId user, Guid skillId, CancellationToken token);
    Task<IReadOnlyList<ProgramSkillLink>> LinksAsync(UserId user, Guid programId, int progressVersion, CancellationToken token);
    Task<ReviewSchedule?> ReviewAsync(UserId user, Guid skillId, CancellationToken token);
    Task<IReadOnlyList<ReviewItem>> DueReviewsAsync(UserId user, DateTimeOffset now, int offset, int limit, CancellationToken token);
    void Add(Skill skill);
    void Add(LearningEvidence evidence);
    void Add(ReviewSchedule schedule);
    void Add(ProgramSkillLink link);
    Task<IReadOnlyList<LearningPreference>> PreferencesAsync(UserId user, CancellationToken token);
    Task<IReadOnlyList<PreferenceSignal>> PreferenceSignalsAsync(UserId user, string? discipline, CancellationToken token);
    Task<IReadOnlyList<StrategyObservation>> StrategyObservationsAsync(UserId user, CancellationToken token, string? discipline = null);
    void Add(LearningPreference preference);
    void Remove(LearningPreference preference);
}

public sealed record SkillPage(IReadOnlyList<Skill> Skills, int Number, bool HasNext);

public sealed record ReviewItem(Skill Skill, ReviewSchedule Schedule);
public sealed record ReviewPage(IReadOnlyList<ReviewItem> Items, int Number, bool HasNext);
public sealed record SkillStatus(Skill Skill, LearnerSkillState State, IReadOnlyList<LearningEvidence> Evidence)
{
    public ReviewSchedule? Review { get; init; }
}

public sealed partial class KnowledgeService(IKnowledgeStore store, TimeProvider clock)
{
    public const int PageSize = 10;
    public const int MaxPageNumber = int.MaxValue / PageSize;

    public Task<IReadOnlyList<ProgramSkillLink>> LinksAsync(LearningProgram program, CancellationToken token)
    {
        Validate(program.UserId, token);
        return store.LinksAsync(program.UserId, program.Id, program.CurrentRoute.ProgressRootVersion, token);
    }

    public async Task<ProgramSkillLink?> ConfirmTopicAsync(LearningProgram program, string code, Guid skillId, string reason, CancellationToken token)
    {
        Validate(program.UserId, token);
        if (program.DiagnosticPending || !program.CurrentRoute.Topics.Any(t => t.Code == code) ||
            string.IsNullOrWhiteSpace(reason) || reason.Length > ProgramSkillLink.MaxReasonLength) return null;
        var skill = await store.FindAsync(program.UserId, skillId, token);
        if (skill is null) return null;
        var existing = (await LinksAsync(program, token)).SingleOrDefault(l => l.TopicCode == code);
        if (existing is not null) return existing.SkillId == skillId ? existing : null;
        // Never merge or relabel an identity that already has lessons and evidence.
        var topicSkill = await store.FindTopicAsync(program.UserId, program.Id, program.CurrentRoute.Version, code, token);
        if (topicSkill is not null && topicSkill.Id != skillId) return null;
        token.ThrowIfCancellationRequested();
        var link = ProgramSkillLink.Confirm(program, code, skill, reason, clock.GetUtcNow());
        store.Add(link);
        return link;
    }

    public async Task AttachAsync(Lesson lesson, string description, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        if (lesson.SkillId is not null) return;
        var skill = lesson.ProgramId is Guid programId
            ? await store.FindTopicAsync(lesson.UserId, programId, lesson.RouteVersion!.Value, lesson.TopicCode!, token)
            : null;
        token.ThrowIfCancellationRequested();
        if (skill is null)
        {
            skill = Skill.Create(lesson.UserId, lesson.Topic, description);
            store.Add(skill);
        }
        lesson.LinkToSkill(skill);
    }

    public async Task<LearningEvidence> RecordAnswerAsync(Lesson lesson, string source, CancellationToken token)
    {
        Validate(lesson.UserId, token);
        var evidence = LearningEvidence.FromAnswer(lesson, clock.GetUtcNow(), source);
        if (lesson.GoalAssessmentRouteVersion is not null || evidence.AssessmentStatus == AnswerAssessmentStatus.Inconclusive)
        {
            store.Add(evidence);
            return evidence;
        }
        var schedule = await store.ReviewAsync(evidence.UserId, evidence.SkillId, token);
        token.ThrowIfCancellationRequested();
        if (schedule is null) store.Add(ReviewSchedule.FromAnswer(evidence));
        else schedule.Record(evidence);
        store.Add(evidence);
        return evidence;
    }

    internal async Task<LearnerSkillState> StateWithAnswerAsync(LearningEvidence evidence, CancellationToken token)
    {
        var history = await store.EvidenceAsync(evidence.UserId, evidence.SkillId, token);
        return LearnerSkillState.Evaluate(history.Append(evidence));
    }

    public Task<ReviewSchedule?> ReviewAsync(UserId user, Guid skillId, CancellationToken token)
    {
        Validate(user, token);
        return store.ReviewAsync(user, skillId, token);
    }

    public bool IsDue(ReviewSchedule schedule) => schedule.IsDue(clock.GetUtcNow());

    public SharedSkillContext SharedContext(SkillStatus status, ProgramSkillLink link)
    {
        if (link.UserId != status.Skill.UserId || link.SkillId != status.Skill.Id)
            throw new ArgumentException("The link and assessment must refer to the same learner and skill.", nameof(link));
        var now = clock.GetUtcNow();
        var current = status.State is { Mastery: SkillMastery.Demonstrated, EvidenceSummary.Retention: true } &&
            status.Review is { } review && !review.IsDue(now) &&
            LearnerSkillState.HasRecentRetention(status.Evidence, now, TimeSpan.FromDays(30));
        return new(status.Skill.Description, current ? status.State : LearnerSkillState.Evaluate([]))
        {
            IdentityBasis = link.Reason,
            NeedsVerification = !current
        };
    }

    public void Defer(ReviewSchedule schedule, ReviewDeferral deferral) => schedule.Defer(clock.GetUtcNow(), deferral);

    public async Task<ReviewPage> ReviewsAsync(UserId user, CancellationToken token, int page = 1)
    {
        Validate(user, token);
        if (page is < 1 or > MaxPageNumber) throw new ArgumentOutOfRangeException(nameof(page));
        var items = await store.DueReviewsAsync(user, clock.GetUtcNow(), (page - 1) * PageSize, PageSize + 1, token);
        return new(items.Take(PageSize).ToArray(), page, items.Count > PageSize);
    }

    public Task<Skill?> FindAsync(UserId user, Guid skillId, CancellationToken token)
    {
        Validate(user, token);
        return store.FindAsync(user, skillId, token);
    }

    public Task<IReadOnlyDictionary<string, SkillStatus>> TopicStatusesAsync(LearningProgram program, CancellationToken token)
    {
        Validate(program.UserId, token);
        return store.TopicStatusesAsync(program, token);
    }

    public async Task<SkillStatus?> TopicStatusAsync(UserId user, Guid programId, int version, string code, CancellationToken token)
    {
        Validate(user, token);
        var skill = await store.FindTopicAsync(user, programId, version, code, token);
        return skill is null ? null : await StatusAsync(user, skill.Id, token);
    }

    public async Task<SkillPage> ListAsync(UserId user, CancellationToken token, int page = 1)
    {
        Validate(user, token);
        if (page is < 1 or > MaxPageNumber) throw new ArgumentOutOfRangeException(nameof(page));
        var skills = await store.ListAsync(user, (page - 1) * PageSize, PageSize + 1, token);
        return new(skills.Take(PageSize).ToArray(), page, skills.Count > PageSize);
    }

    public async Task<SkillStatus?> StatusAsync(UserId user, Guid skillId, CancellationToken token)
    {
        var skill = await FindAsync(user, skillId, token);
        if (skill is null) return null;
        var evidence = await store.EvidenceAsync(user, skillId, token);
        return new(skill, LearnerSkillState.Evaluate(evidence), evidence)
        {
            Review = await store.ReviewAsync(user, skillId, token)
        };
    }

    private static void Validate(UserId user, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        if (!user.IsValid) throw new ArgumentException("Invalid user.", nameof(user));
    }
}
