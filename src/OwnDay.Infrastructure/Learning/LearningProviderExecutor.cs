using System.Diagnostics;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using OwnDay.Infrastructure.Diagnostics;
using OwnDay.Application.Learning;
using OwnDay.Application.Learning.Requests;
using OwnDay.Application.Inbox.Analysis;
using OwnDay.Application.Inbox.Observability;
using OwnDay.Infrastructure.OpenAIAnalysis;
using OwnDay.Application.Dialogue;
using OwnDay.Infrastructure.Persistence;

namespace OwnDay.Infrastructure.Learning;

// Physical calls retain their slots until the actual adapter task completes. An
// unresponsive call closes admission on this Host, including after logical timeout.
public sealed class LearningProviderCallGate(IOptions<LearningRequestProcessingOptions> options) : IDisposable
{
    private readonly Lock _lock = new();
    private readonly HashSet<Task> _unresponsive = [];
    private int _activeCalls;
    private bool _stopped;

    public bool TryEnter()
    {
        lock (_lock)
        {
            if (_stopped || _unresponsive.Count != 0 || _activeCalls >= options.Value.Parallelism) return false;
            _activeCalls++;
            return true;
        }
    }

    public void Release()
    {
        lock (_lock)
        {
            if (_activeCalls == 0) throw new InvalidOperationException("No provider call owns a slot.");
            _activeCalls--;
        }
    }

    public void MarkUnresponsive(Task task)
    {
        if (task.IsCompleted)
        {
            _ = task.Exception;
            return;
        }
        lock (_lock) _unresponsive.Add(task);
        task.ConfigureAwait(false).GetAwaiter().OnCompleted(() =>
        {
            _ = task.Exception; // Observe late faults; a late result never applies Domain state.
            lock (_lock) _unresponsive.Remove(task);
        });
    }

    public void Dispose()
    {
        lock (_lock) _stopped = true;
    }
}

public sealed record LearningProviderExecution(string? Result = null, LessonProviderFailure? Failure = null,
    bool Unknown = false, bool OwnershipLost = false);

public sealed class LearningProviderExecutor(IServiceScopeFactory scopes, IOptions<LearningRequestProcessingOptions> options,
    LearningProviderCallGate gate, ILogger<LearningProviderExecutor> logger, DiagnosticJournal? journal = null,
    DiagnosticText? diagnosticText = null)
{
    public async Task<LearningProviderExecution> ExecuteAsync(LearningRequestLease lease, LearningProviderStep step, CancellationToken token)
    {
        for (var retry = 0; retry < options.Value.MaxProviderAttempts; retry++)
        {
            token.ThrowIfCancellationRequested();
            if (!gate.TryEnter()) return new(Failure: LessonProviderFailure.Unavailable);
            EfLearningRequestStore.AttemptAdmission admission;
            try
            {
                await using var scope = scopes.CreateAsyncScope();
                admission = await scope.ServiceProvider.GetRequiredService<EfLearningRequestStore>().BeginAttemptAsync(
                    lease, step.Ordinal, options.Value.MaxProviderAttempts, TimeSpan.FromSeconds(options.Value.ProviderTimeoutSeconds + options.Value.LeaseSeconds), token);
            }
            catch { gate.Release(); throw; }
            if (admission.Id is not { } attemptId)
            {
                gate.Release();
                return new(Failure: LessonProviderFailure.Unavailable, Unknown: admission.Unknown, OwnershipLost: admission.OwnershipLost);
            }
            // The underlying task owns both its scope and slot, even if the caller
            // stops waiting. No tracked preparation objects enter that scope.
            var started = Stopwatch.GetTimestamp();
            var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(options.Value.ProviderTimeoutSeconds));
            var timeoutToken = timeout.Token;
            var deadline = CancellationTokenSource.CreateLinkedTokenSource(token, timeoutToken);
            var invocationToken = deadline.Token;
            using var diagnostics = DiagnosticJournal.Enter(DiagnosticJournal.Active is { } context
                ? context with { Invocation = attemptId, Step = step.Ordinal, Purpose = step.Kind,
                    PromptVersion = step.Version, Attempt = admission.Number } : null);
            journal?.Write("llm", "provider_attempt_admitted", new(Kind: step.Kind, Step: step.Ordinal,
                PromptVersion: step.Version), entity: attemptId, detail: () => new
                {
                    step.Version, input = diagnosticText?.Json(step.Input)
                });
            var physical = InvokePhysicalAsync(attemptId, step, deadline, timeout);
            LearningProviderExecution result;
            try { result = await physical.WaitAsync(invocationToken); }
            catch (OperationCanceledException)
            {
                gate.MarkUnresponsive(physical);
                var caller = DiagnosticJournal.Active?.WorkerStoppingToken == token ? "worker_shutdown" : "caller";
                var source = (token.IsCancellationRequested, timeoutToken.IsCancellationRequested) switch
                {
                    (true, true) => caller + "_and_worker_deadline",
                    (true, false) => caller,
                    (false, true) => "worker_deadline",
                    _ => "unknown"
                };
                journal?.Write("llm", "provider_outcome_unknown", new(Kind: step.Kind, Step: step.Ordinal,
                    CancellationSource: source, DeadlineSeconds: options.Value.ProviderTimeoutSeconds,
                    DurationMs: (long)Stopwatch.GetElapsedTime(started).TotalMilliseconds, Status: "unknown"),
                    "warning", attemptId);
                token.ThrowIfCancellationRequested();
                return new(Unknown: true);
            }
            if (result.Unknown || result.Failure != LessonProviderFailure.HttpError ||
                retry + 1 == options.Value.MaxProviderAttempts) return result;
            journal?.Write("llm", "provider_retry_scheduled", new(Kind: step.Kind, Step: step.Ordinal, WaitMs: 200),
                "warning", attemptId);
            await Task.Delay(200, token);
        }
        return new(Failure: LessonProviderFailure.Unavailable);
    }

    private async Task<LearningProviderExecution> InvokePhysicalAsync(Guid attemptId, LearningProviderStep step, CancellationTokenSource deadline, CancellationTokenSource timeout)
    {
        var outcome = "unexpected_failure";
        LearningProviderUsage? usage = null;
        try
        {
            await using var scope = scopes.CreateAsyncScope();
            var services = scope.ServiceProvider;
            usage = services.GetRequiredService<LearningProviderUsage>();
            using (var input = JsonDocument.Parse(step.Input))
            {
                if (input.RootElement.TryGetProperty("preferredLocale", out var locale))
                    usage.PreferredLocale = locale.GetString();
            }
            var providerOptions = services.GetRequiredService<IOptions<OpenAIInboxAnalysisOptions>>().Value;
            usage.LedgerAttemptId = await services.GetRequiredService<IOpenAIRequestLedger>().AdmitLearningAsync(attemptId,
                new InboxAnalyzerDescriptor(providerOptions.Model, step.Kind + "-v" + step.Version,
                    (step.Kind == "intent" ? "learning-intent-v" : "learning-v") + step.Version,
                    ReasoningEffort: step.Kind == "intent" && providerOptions.Model == "gpt-6-luna" ? "none" : null,
                    MaxOutputTokens: step.Kind == "intent" ? Math.Min(512, providerOptions.MaxOutputTokens) : providerOptions.MaxOutputTokens,
                    TimeoutSeconds: providerOptions.TimeoutSeconds), deadline.Token);
            if (usage.LedgerAttemptId is null) throw new LessonProviderException(LessonProviderFailure.BudgetLimit);
            var result = await InvokeAsync(scope.ServiceProvider, step, deadline.Token);
            deadline.Token.ThrowIfCancellationRequested();
            journal?.Write("llm", "provider_proposal", new(Kind: step.Kind, Step: step.Ordinal,
                PromptVersion: step.Version), entity: attemptId, detail: () => new
                {
                    step.Version, result = diagnosticText?.Json(result)
                });
            outcome = "succeeded";
            return new(Result: result);
        }
        catch (LessonProviderException failure)
        {
            journal?.Write("llm", "provider_attempt_failed", new(Error: failure.Reason.ToString(), Kind: step.Kind,
                Step: step.Ordinal), "error", attemptId);
            if (failure.OutcomeUnknown || failure.Reason == LessonProviderFailure.Timeout)
            {
                outcome = "outcome_unknown";
                return new(Unknown: true);
            }
            outcome = failure.Reason == LessonProviderFailure.HttpError
                ? "transient_failure" : "permanent_failure";
            return new(Failure: failure.Reason);
        }
        catch (OperationCanceledException)
        {
            outcome = "cancelled";
            throw;
        }
        finally
        {
            journal?.Write("llm", "provider_attempt_finished", new(Status: outcome, Kind: step.Kind, Step: step.Ordinal),
                entity: attemptId);
            // Bounded invocation/financial reconciliation outlives the logical
            // deadline/Host token, without changing checkpoints or Domain state.
            using var reconciliation = new CancellationTokenSource(TimeSpan.FromSeconds(5));
            try
            {
                await using var scope = scopes.CreateAsyncScope();
                if (usage?.LedgerAttemptId is { } ledgerId)
                    await scope.ServiceProvider.GetRequiredService<IOpenAIRequestLedger>().FinishAsync(ledgerId,
                        outcome == "succeeded" ? "response" : outcome, usage.Response, reconciliation.Token);
                await scope.ServiceProvider.GetRequiredService<EfLearningRequestStore>().FinishAttemptAsync(attemptId, outcome, reconciliation.Token);
            }
            catch (Exception exception)
            {
                logger.LogWarning("Learning attempt {AttemptId} remains unknown ({ErrorType}).", attemptId, exception.GetType().Name);
            }
            deadline.Dispose();
            timeout.Dispose();
            gate.Release();
        }
    }

    private static async Task<string> InvokeAsync(IServiceProvider services, LearningProviderStep step, CancellationToken token)
    {
        object result;
        switch (step.Kind)
        {
            case "intent":
                result = await services.GetRequiredService<ILearningIntentResolver>().ResolveAsync(step.ReadInput<LearningIntentInput>(), token);
                break;
            case "generate" or LearningProviderSession.ContinuationStep:
                result = await services.GetRequiredService<ILessonTeacher>().GenerateAsync(step.ReadInput<LessonRequest>(), token);
                break;
            case "assess":
                var assessment = step.ReadInput<LessonAssessmentInput>();
                result = await services.GetRequiredService<ILessonTeacher>().AssessAsync(assessment.Lesson, assessment.Answer, token);
                break;
            case "interpret_choice":
                result = await services.GetRequiredService<ILessonTeacher>().InterpretChoiceAsync(step.ReadInput<ChoiceInterpretationInput>(), token);
                break;
            case "explain":
                var explanation = step.ReadInput<LessonExplanationInput>();
                result = await services.GetRequiredService<ILessonTeacher>().ExplainAsync(explanation.Lesson, explanation.Request, explanation.Kind, token);
                break;
            case "plan":
                result = await services.GetRequiredService<ICurriculumPlanner>().PlanAsync(step.ReadInput<CurriculumRequest>(), token);
                break;
            case "teach":
                result = await services.GetRequiredService<ITeachingPlanner>().ProposeAsync(step.ReadInput<TeachingInput>().ToRequest(), token);
                break;
            default: throw new InvalidOperationException("Unsupported Learning provider step.");
        }
        return JsonSerializer.Serialize(result, JsonSerializerOptions.Web);
    }
}
