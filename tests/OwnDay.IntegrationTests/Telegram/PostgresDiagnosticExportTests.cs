using System.IO.Compression;
using System.Data.Common;
using System.Text.Json;
using Microsoft.AspNetCore.Hosting;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Npgsql;
using OwnDay.Application.Learning.Requests;
using OwnDay.Application.Learning;
using OwnDay.Application.TesterMode;
using OwnDay.Infrastructure.Diagnostics;
using OwnDay.Infrastructure.Learning;
using OwnDay.Infrastructure.Persistence;
using OwnDay.Domain.Learning;
using OwnDay.Infrastructure.Telegram.Delivery;
using Xunit;

namespace OwnDay.IntegrationTests.Telegram;

public sealed partial class PostgresTesterModeTests
{
    [Fact]
    public async Task BuildAsync_PreAuthorizationBatch_ExplainsAllMissingDetailsAfterAuthorization()
    {
        using var host = Host();
        using var client = host.CreateClient();
        var journal = host.Services.GetRequiredService<DiagnosticJournal>();
        var correlation = Guid.NewGuid();
        DiagnosticJournal.Context? context = null;
        await EventuallyAsync(async () =>
            (context = await journal.CaptureAsync(Tester, correlation, null, null, default)) is not null);
        Assert.NotNull(context);
        Assert.False(context.Detailed);
        using (DiagnosticJournal.Enter(context))
        {
            for (var index = 0; index < 128; index++)
                journal.Write("telegram", "request_received", detail: () => new { text = "before access" });
        }
        await AuthorizeAsync(client);
        using var writer = ActivatorUtilities.CreateInstance<DiagnosticWriter>(host.Services);
        await writer.StartAsync(default);
        await EventuallyAsync(async () =>
        {
            await using var db = Open();
            return await db.Set<DiagnosticEvent>().CountAsync(row =>
                row.OwnerId == Tester.Value && row.Code == "request_received") == 128;
        });
        await writer.StopAsync(default);
        await using var scope = host.Services.CreateAsyncScope();
        var export = await scope.ServiceProvider.GetRequiredService<DiagnosticExportReader>().BuildAsync(Job(DiagnosticExportMode.Full), default);
        using var archive = new ZipArchive(new MemoryStream(export.Bytes!));
        using var stream = Assert.Single(archive.Entries).Open();
        using var package = await JsonDocument.ParseAsync(stream);
        var timeline = package.RootElement.GetProperty("timeline").EnumerateArray().ToArray();
        Assert.Equal(128, timeline.Length);
        Assert.All(timeline, item =>
        {
            Assert.Equal(JsonValueKind.Null, item.GetProperty("data").GetProperty("detail").ValueKind);
            Assert.Equal("tester_unauthorized", item.GetProperty("detailStatus").GetString());
        });
        Assert.DoesNotContain("before access", package.RootElement.GetRawText());
    }

    [Fact]
    public async Task Post_Feedback_IsPrivateIdempotentAndExportedByOwner()
    {
        using var host = Host();
        using var client = host.CreateClient();
        await PostAsync(client, 990, "/feedback unauthorized");
        await AuthorizeAsync(client);
        await PostAsync(client, 991, "/learn_next");
        await PostAsync(client, 992, "/feedback Wrong exercise");
        await PostAsync(client, 992, "/feedback duplicate");
        await PostAsync(client, 993, "/feedback password=private");
        await PostAsync(client, 995, "/feedback invalid\0comment");
        await using var db = Open();
        var incidents = await db.Set<DiagnosticEvent>().Where(row => row.Code == DiagnosticIncident.Code).ToListAsync();
        Assert.Equal(3, incidents.Count);
        Assert.DoesNotContain(incidents, row => row.Data.Contains("invalid", StringComparison.Ordinal));
        Assert.DoesNotContain(incidents, row => row.Data.Contains("private", StringComparison.Ordinal));
        var incident = Assert.Single(incidents, row => row.Data.Contains("Wrong exercise", StringComparison.Ordinal));
        Assert.NotNull(incident.RequestId);
        Assert.Empty(await db.Set<DiagnosticExportJob>().ToListAsync());
        await PostAsync(client, 994, $"/export incident {incident.Id}");
        var job = Assert.Single(await db.Set<DiagnosticExportJob>().ToListAsync());
        await using var scope = host.Services.CreateAsyncScope();
        var reader = scope.ServiceProvider.GetRequiredService<DiagnosticExportReader>();
        var export = await reader.BuildAsync(job, default);
        using var json = JsonDocument.Parse(export.Bytes!);
        Assert.Equal(incident.Id, json.RootElement.GetProperty("metadata").GetProperty("incidentId").GetGuid());
        var marker = Assert.Single(json.RootElement.GetProperty("timeline").EnumerateArray(),
            item => item.GetProperty("code").GetString() == DiagnosticIncident.Code);
        Assert.Equal(incident.Id, marker.GetProperty("id").GetGuid());
        var foreign = incident with { Id = Guid.NewGuid(), OwnerId = Other.Value };
        db.Add(foreign);
        await db.SaveChangesAsync();
        var denied = await reader.BuildAsync(new DiagnosticExportJob
        {
            Mode = DiagnosticExportMode.Incident, OwnerId = Tester.Value, IncidentId = foreign.Id
        }, default);
        Assert.Equal("incident_unavailable", denied.Error);
        Assert.Null(denied.Bytes);
        await PostAsync(client, 996, "/tester_reset");
        await CallbackAsync(client, 997, (await ReadButtonsAsync())[0]);
        Assert.False(await db.Set<DiagnosticEvent>().AnyAsync(row => row.OwnerId == Tester.Value));
        Assert.True(await db.Set<DiagnosticEvent>().AnyAsync(row => row.OwnerId == Other.Value));
        Assert.False(await db.Set<DiagnosticExportJob>().AnyAsync(row => row.OwnerId == Tester.Value));
    }

    [Fact]
    public async Task Post_ExportRequiresPrivateAuthorizedTester_DoesNotQueueUnauthorizedOrGroupRequests()
    {
        using var host = Host();
        using var client = host.CreateClient();
        await PostAsync(client, 301, "/export");
        await AuthorizeAsync(client);
        using var group = System.Net.Http.Json.JsonContent.Create(new
        {
            update_id = 302,
            message = new { message_id = 302, date = 1790244000, from = new { id = Tester.Value, is_bot = false, first_name = "Tester" },
                chat = new { id = -99999, type = "supergroup" }, text = "/export recent" }
        });
        await TesterModeAuthorizationTests.PostUpdateAsync(client, group, System.Net.HttpStatusCode.OK);
        using var disabled = host.WithWebHostBuilder(builder => builder.UseSetting("TesterMode:Enabled", "false"));
        using var disabledClient = disabled.CreateClient();
        await PostAsync(disabledClient, 303, "/export last");

        await using var db = Open();
        Assert.Empty(await db.Set<DiagnosticExportJob>().ToListAsync());
        Assert.Empty(await db.Set<DiagnosticDocument>().ToListAsync());
        Assert.Equal(2, await db.TelegramOutboxMessages.CountAsync(row => row.Text == "Export requires active Tester Mode."));
    }

    [Fact]
    public async Task BuildAsync_FirstLessonTimesOut_ExplainsFailureAndPreservesProgramAndBudget()
    {
        using var factory = Host();
        using var host = factory.WithWebHostBuilder(builder => builder.ConfigureServices(services =>
        {
            services.AddScoped<ILessonTeacher, WaitingTeacher>();
            services.Configure<LearningRequestProcessingOptions>(options => options.ProviderTimeoutSeconds = 1);
        }));
        using var client = host.CreateClient();
        await AuthorizeAsync(client);
        await using (var db = Open())
        {
            var program = LearningProgram.Create(Tester, "Understand markets", "Beginner", null, "Markets",
                [new("orders", "Compare orders", [])], null);
            db.AddRange(program, LearningContext.Create(program), new TelegramUserLanguage { UserId = Tester.Value, Locale = "en" });
            await db.SaveChangesAsync();
        }
        await PostAsync(client, 501, "/learn_next");
        await using var scope = host.Services.CreateAsyncScope();
        var services = scope.ServiceProvider;
        var lease = await services.GetRequiredService<ILearningRequestStore>().ClaimAsync(TimeSpan.FromSeconds(30), default);
        Assert.NotNull(lease);
        var journal = services.GetRequiredService<DiagnosticJournal>();
        using (DiagnosticJournal.Enter(await journal.CaptureAsync(Tester, lease.RequestId, lease.RequestId, lease.Attempt, default)))
            Assert.True(await services.GetRequiredService<LearningRequestProcessor>().ProcessAsync(lease, 3, default));
        using var writer = ActivatorUtilities.CreateInstance<DiagnosticWriter>(services);
        await writer.StartAsync(default);
        await EventuallyAsync(async () =>
        {
            await using var observer = Open();
            return await observer.Set<DiagnosticEvent>().AnyAsync(row =>
                row.RequestId == lease.RequestId && row.Code == "provider_outcome_unknown");
        });
        await writer.StopAsync(default);
        var export = await services.GetRequiredService<DiagnosticExportReader>().BuildAsync(Job(DiagnosticExportMode.Last), default);
        using var json = JsonDocument.Parse(export.Bytes!);
        var root = json.RootElement;
        var snapshot = root.GetProperty("snapshot");
        Assert.Equal("provider_outcome_unknown", Assert.Single(snapshot.GetProperty("requests").EnumerateArray()).GetProperty("outcome").GetString());
        Assert.Equal(1, snapshot.GetProperty("learning").GetProperty("programs").GetArrayLength());
        Assert.Equal(0, snapshot.GetProperty("learning").GetProperty("lessons").GetArrayLength());
        Assert.Equal(1, snapshot.GetProperty("llmBudget").GetProperty("retainedCallsWithoutCostEstimate").GetInt64());
        Assert.Equal(1, root.GetProperty("summary").GetProperty("selectedTimeline").GetProperty("timedOutAttempts").GetInt32());
        var timeline = root.GetProperty("timeline").EnumerateArray().ToArray();
        Assert.Contains(timeline, row => row.GetProperty("detailStatus").GetString() == "present");
        Assert.Contains(timeline, row => row.GetProperty("detailStatus").GetString() == "not_applicable");
        Assert.Equal(timeline.Length, root.GetProperty("summary").GetProperty("selectedTimeline")
            .GetProperty("detailCounts").EnumerateObject().Sum(pair => pair.Value.GetInt32()));
        var failure = Assert.Single(timeline, row => row.GetProperty("code").GetString() == "provider_outcome_unknown");
        var fields = failure.GetProperty("data").GetProperty("fields");
        Assert.Equal("worker_deadline", fields.GetProperty("cancellationSource").GetString());
        Assert.Equal(1, fields.GetProperty("deadlineSeconds").GetInt32());
        Assert.Equal("generate", fields.GetProperty("kind").GetString());
        Assert.Equal("initial_recognition_check", Assert.Single(timeline, row =>
            row.GetProperty("code").GetString() == "generation_policy_prepared").GetProperty("data")
            .GetProperty("detail").GetProperty("formatReason").GetString());
        Assert.Contains("No new lesson was created", root.GetRawText());

        using var package = await IncidentAsync(client, services);
        var replay = package.RootElement.GetProperty("replay");
        Assert.Contains("unknown_provider_outcome", replay.GetProperty("gaps").EnumerateArray().Select(gap => gap.GetString()));
        Assert.Throws<InvalidDataException>(() => new RecordedLessonTeacher(package.RootElement, failure.GetProperty("entityId").GetGuid()));
    }

    [Fact]
    public async Task BuildAsync_AssessedAnswerWithFailedContinuation_ExplainsDecisionWithoutReplyText()
    {
        using var factory = Host();
        using var host = factory.WithWebHostBuilder(builder =>
        {
            builder.UseSetting("InboxAnalysis:CostControl:MonthlyUserCallLimit", "4");
            builder.ConfigureServices(services => services.AddScoped<ILessonTeacher, FailingContinuationTeacher>());
        });
        using var client = host.CreateClient();
        await AuthorizeAsync(client);
        Guid lessonId;
        await using (var db = Open())
        {
            var program = LearningProgram.Create(Tester, "Understand fractions", "Beginner", null, "Math",
                [new("compare", "Compare fractions", []), new("add", "Add fractions", ["compare"])], null);
            var lesson = Lesson.Start(Tester, "Compare fractions", "Theory", "Compare two fractions.");
            lesson.LinkToProgram(program, "compare");
            lessonId = lesson.Id;
            db.AddRange(program, LearningContext.Create(program), lesson);
            await db.SaveChangesAsync();
        }
        await PostAsync(client, 501, "/answer A response used only for this test.");
        await using var scope = host.Services.CreateAsyncScope();
        var services = scope.ServiceProvider;
        var lease = await services.GetRequiredService<ILearningRequestStore>().ClaimAsync(TimeSpan.FromSeconds(30), default);
        Assert.NotNull(lease);
        var journal = services.GetRequiredService<DiagnosticJournal>();
        using (DiagnosticJournal.Enter(await journal.CaptureAsync(Tester, lease.RequestId, lease.RequestId, lease.Attempt, default)))
            Assert.True(await services.GetRequiredService<LearningRequestProcessor>().ProcessAsync(lease, 3, default));
        using var writer = ActivatorUtilities.CreateInstance<DiagnosticWriter>(services);
        await writer.StartAsync(default);
        await EventuallyAsync(async () =>
        {
            await using var observer = Open();
            return await observer.Set<DiagnosticEvent>().AnyAsync(row => row.RequestId == lease.RequestId &&
                row.Code == "answer_followup_proposed");
        });
        await writer.StopAsync(default);

        var export = await services.GetRequiredService<DiagnosticExportReader>().BuildAsync(Job(DiagnosticExportMode.Last), default);
        using var json = JsonDocument.Parse(export.Bytes!);
        var turn = Assert.Single(json.RootElement.GetProperty("transcript").EnumerateArray());
        Assert.Equal(lessonId, turn.GetProperty("lessonId").GetGuid());
        var trace = turn.GetProperty("decisionTrace").EnumerateArray().Select(item => item.GetProperty("code").GetString()).ToArray();
        Assert.Contains("provider_proposal", trace);
        Assert.Contains("state_change_committed", trace);
        var mastery = Assert.Single(json.RootElement.GetProperty("snapshot").GetProperty("knowledge")
            .GetProperty("evidence").EnumerateArray()).GetProperty("reconstructedMastery");
        Assert.Equal("derived_from_current_evidence", mastery.GetProperty("status").GetString());
        Assert.Equal(LearnerSkillState.Evaluate([]).Mastery.ToString(), mastery.GetProperty("previous").GetString(), ignoreCase: true);
        Assert.Equal("/answer A response used only for this test.", turn.GetProperty("message").GetString());
        Assert.Equal("assessed", turn.GetProperty("assessment").GetString());
        Assert.Equal("NextMaterialUnavailable", turn.GetProperty("proposedAction").GetString());
        Assert.NotEmpty(turn.GetProperty("replies").EnumerateArray());
        var decision = Assert.Single(json.RootElement.GetProperty("timeline").EnumerateArray(),
            row => row.GetProperty("code").GetString() == "answer_followup_proposed");
        var detail = decision.GetProperty("data").GetProperty("detail");
        Assert.Equal("NextMaterialUnavailable", detail.GetProperty("fallback").GetString());
        Assert.NotEqual(Guid.Empty, detail.GetProperty("skillId").GetGuid());
        Assert.Equal("assessed", detail.GetProperty("assessmentResult").GetString());
        Assert.Equal("Independent", detail.GetProperty("assistance").GetString());
        Assert.DoesNotContain("A response used only for this test.", detail.GetRawText());
        await using var saved = Open();
        Assert.Equal(lessonId, Assert.Single(await saved.Set<LearningEvidence>().ToListAsync()).LessonId);

        using var package = await IncidentAsync(client, services);
        var root = package.RootElement;
        var replay = root.GetProperty("replay");
        Assert.Equal("partial", replay.GetProperty("status").GetString());
        var contract = Assert.Single(replay.GetProperty("expectedTransitions").EnumerateArray());
        var snapshot = root.GetProperty("snapshot");
        Assert.Equal(contract.GetProperty("to").GetString(),
            Assert.Single(snapshot.GetProperty("requests").EnumerateArray()).GetProperty("status").GetString());
        Assert.Equal(contract.GetProperty("appliedOperation").GetString(),
            Assert.Single(snapshot.GetProperty("requestOperations").EnumerateArray()).GetProperty("step").GetString());
        Assert.NotEmpty(replay.GetProperty("committedChangeEventIds").EnumerateArray());
        var operations = replay.GetProperty("operations").EnumerateArray().ToArray();
        var assessment = Assert.Single(operations, op => op.GetProperty("resultEventId").ValueKind == JsonValueKind.String);
        var teacher = new RecordedLessonTeacher(root, assessment.GetProperty("attemptId").GetGuid());
        var input = teacher.Input<LessonAssessmentInput>();
        Assert.Equal(lessonId, input.Lesson.Id);
        var result = await teacher.AssessAsync(input.Lesson, input.Answer, default);
        Assert.True(result.IsCorrect);
        Assert.Equal("The claim was correct.", result.Feedback);
        var restored = Lesson.Start(Tester, input.Lesson.Topic, input.Lesson.Theory, input.Lesson.Question);
        Assert.Equal(input.Lesson.Status, restored.Status);
        restored.Complete(input.Answer, result.Feedback, result.IsCorrect);
        var observed = Assert.Single(root.GetProperty("snapshot").GetProperty("learning").GetProperty("lessons").EnumerateArray());
        Assert.Equal(observed.GetProperty("isCorrect").GetBoolean(), restored.IsCorrect);
        Assert.Equal(observed.GetProperty("answer").GetString(), restored.Answer);
        Assert.Equal(observed.GetProperty("status").GetString(), restored.Status.ToString(), ignoreCase: true);
        await Assert.ThrowsAsync<InvalidDataException>(() => teacher.AssessAsync(input.Lesson, "changed", default));
        var continuation = Assert.Single(operations, op => op.GetProperty("failureEventId").ValueKind == JsonValueKind.String);
        var failed = new RecordedLessonTeacher(root, continuation.GetProperty("attemptId").GetGuid());
        var error = await Assert.ThrowsAsync<LessonProviderException>(() => failed.GenerateAsync(failed.Input<LessonRequest>(), default));
        Assert.Equal(LessonProviderFailure.PermanentHttpError, error.Reason);
    }

    private async Task<JsonDocument> IncidentAsync(HttpClient client, IServiceProvider services)
    {
        await PostAsync(client, 502, "/feedback");
        await using var db = Open();
        var incident = await db.Set<DiagnosticEvent>().SingleAsync(row => row.Code == DiagnosticIncident.Code);
        await PostAsync(client, 503, $"/export incident {incident.Id}");
        var job = await db.Set<DiagnosticExportJob>().SingleAsync();
        var export = await services.GetRequiredService<DiagnosticExportReader>().BuildAsync(job, default);
        return JsonDocument.Parse(export.Bytes!);
    }

    private sealed class FailingContinuationTeacher : ILessonTeacher
    {
        public Task<LessonMaterial> GenerateAsync(LessonRequest request, CancellationToken token) =>
            throw new LessonProviderException(LessonProviderFailure.PermanentHttpError);
        public Task<LessonAssessment> AssessAsync(Lesson lesson, string answer, CancellationToken token) =>
            Task.FromResult(new LessonAssessment("The claim was correct.", true));
        public Task<LessonAssessment> AssessAsync(LessonSnapshot lesson, string answer, CancellationToken token) =>
            Task.FromResult(new LessonAssessment("The claim was correct.", true));
        public Task<LessonExplanation> ExplainAsync(Lesson lesson, string request, LessonInteractionKind kind, CancellationToken token) =>
            throw new InvalidOperationException();
    }

    private sealed class WaitingTeacher : ILessonTeacher
    {
        public async Task<LessonMaterial> GenerateAsync(LessonRequest request, CancellationToken token)
        {
            await Task.Delay(Timeout.InfiniteTimeSpan, token);
            throw new InvalidOperationException("The deadline must interrupt generation.");
        }

        public Task<LessonAssessment> AssessAsync(Lesson lesson, string answer, CancellationToken token) =>
            throw new InvalidOperationException();
        public Task<LessonExplanation> ExplainAsync(Lesson lesson, string request, LessonInteractionKind kind, CancellationToken token) =>
            throw new InvalidOperationException();
    }

    [Fact]
    public async Task BuildAsync_AllModes_UsesOwnerSnapshotAndStableWindowAndSelectsNewestReceipt()
    {
        using var host = Host();
        using var client = host.CreateClient();
        await AuthorizeAsync(client);
        var now = DateTime.UtcNow;
        var latest = new LearningRequest
        {
            UserId = Tester, ChatId = Tester.Value, Sequence = 2, SourceKey = "test:latest", SourceUpdateId = 402,
            NormalizedInput = "{}", Status = LearningRequestStatus.Ready, Outcome = null, ReceivedAt = now.AddMinutes(-2),
            AvailableAt = now.AddMinutes(-2)
        };
        var completed = new LearningRequest
        {
            UserId = Tester, ChatId = Tester.Value, Sequence = 1, SourceKey = "test:completed", SourceUpdateId = 401,
            NormalizedInput = "{}", Status = LearningRequestStatus.Completed, ReceivedAt = now.AddMinutes(-3),
            AvailableAt = now.AddMinutes(-3), CompletedAt = now.AddMinutes(-1), Outcome = "diagnostic_provider_unavailable"
        };
        var ids = Enumerable.Range(1, 103).Select(i => new Guid(i, 0, 0, new byte[8])).ToArray();
        await using (var db = Open())
        {
            SeedLearning(db, Tester, "My private goal");
            SeedLearning(db, Other, "Someone else's private goal");
            db.TelegramUserLanguages.Add(new() { UserId = Other.Value, Locale = "ru" });
            var attempt = new LearningProviderAttempt { RequestId = completed.Id, Ordinal = 0,
                Number = 1, LeaseToken = Guid.NewGuid(), StartedAt = now };
            db.Add(new LearningProviderStep { RequestId = completed.Id, Ordinal = 0,
                Kind = "generate", Input = "{}", Fingerprint = "fixture", TargetStamp = "fixture" });
            db.Add(attempt);
            db.OpenAIRequestAttempts.Add(new() { Id = Guid.NewGuid(), UserId = Tester.Value, Model = "fixture",
                LearningProviderAttemptId = attempt.Id, StartedAt = now, ReservedTokens = 100, ChargedTokens = 100 });
            db.Add(new OpenAIBudgetCarryover { UserId = Other.Value, Month = DateOnly.FromDateTime(now),
                CallCount = 3, ChargedTokens = 999 });
            db.AddRange(latest, completed);
            db.AddRange(ids.Select((id, index) =>
            {
                var row = Event(id, Tester.Value, now.AddMinutes(-1), latest.Id);
                return index < 101 ? row : row with
                {
                    Category = "llm", EntityId = attempt.Id, Code = "provider_outcome_unknown", Severity = "warning",
                    Data = """{"fields":{"status":"unknown","cancellationSource":"worker_deadline"}}"""
                };
            }));
            db.AddRange(Event(Guid.NewGuid(), Tester.Value, now.AddHours(-25), latest.Id),
                Event(Guid.NewGuid(), Tester.Value, now.AddDays(-31), latest.Id),
                Event(Guid.NewGuid(), Other.Value, now.AddMinutes(-1), latest.Id, "other_owner_secret"));
            await db.SaveChangesAsync();
        }

        await using var scope = host.Services.CreateAsyncScope();
        var reader = scope.ServiceProvider.GetRequiredService<DiagnosticExportReader>();
        var recent = await reader.BuildAsync(Job(DiagnosticExportMode.Recent), default);
        using (var json = JsonDocument.Parse(recent.Bytes!))
        {
            var rows = json.RootElement.GetProperty("timeline").EnumerateArray().ToArray();
            var timeline = json.RootElement.GetProperty("summary").GetProperty("selectedTimeline");
            Assert.Equal(1, timeline.GetProperty("timedOutAttempts").GetInt32());
            Assert.Equal(1, timeline.GetProperty("unknownOutcomeAttempts").GetInt32());
            var snapshot = json.RootElement.GetProperty("snapshot");
            Assert.Equal("export_receipt", snapshot.GetProperty("userSettings").GetProperty("source").GetString());
            var budget = snapshot.GetProperty("llmBudget");
            Assert.Equal(1, budget.GetProperty("calls").GetInt64());
            Assert.Equal(100, budget.GetProperty("pendingReservedTokens").GetInt64());
            Assert.Equal(1, budget.GetProperty("retainedCallsWithoutCostEstimate").GetInt64());
            Assert.Equal(100, rows.Length);
            Assert.Equal(ids.Skip(3), rows.Select(row => row.GetProperty("id").GetGuid()));
            var counts = json.RootElement.GetProperty("summary").GetProperty("currentState").GetProperty("requests");
            Assert.Equal(1, counts.GetProperty("pendingRequests").GetInt32());
            Assert.Equal(1, counts.GetProperty("failedRequests").GetInt32());
            Assert.Equal(0, counts.GetProperty("successfulRequests").GetInt32());
        }
        var last = await reader.BuildAsync(Job(DiagnosticExportMode.Last), default);
        using (var json = JsonDocument.Parse(last.Bytes!))
        {
            Assert.Equal(latest.Id, json.RootElement.GetProperty("metadata").GetProperty("requestId").GetGuid());
            Assert.Equal("ready", Assert.Single(json.RootElement.GetProperty("snapshot").GetProperty("requests").EnumerateArray()).GetProperty("status").GetString());
            Assert.Equal(104, json.RootElement.GetProperty("timeline").GetArrayLength());
        }
        var full = await reader.BuildAsync(Job(DiagnosticExportMode.Full), default);
        using var archive = new ZipArchive(new MemoryStream(full.Bytes!));
        var file = Assert.Single(archive.Entries);
        Assert.Equal("diagnostics.json", file.FullName);
        using var stream = file.Open();
        using var document = await JsonDocument.ParseAsync(stream);
        Assert.Equal(104, document.RootElement.GetProperty("timeline").GetArrayLength());
        Assert.All(document.RootElement.GetProperty("completeness").GetProperty("sections").EnumerateObject(),
            section => Assert.Equal("complete", section.Value.GetProperty("status").GetString()));
        var serialized = document.RootElement.GetRawText();
        Assert.Contains("My private goal", serialized);
        Assert.DoesNotContain("Someone else", serialized);
        Assert.DoesNotContain("other_owner_secret", serialized);
        Assert.DoesNotContain("integration-test-webhook-secret", serialized);
    }

    [Fact]
    public async Task Post_DuplicateExport_QueuesOnceAndDoesNotBlockRepliesDuringUploadOrBackoff()
    {
        using var host = Host();
        using var client = host.CreateClient();
        await AuthorizeAsync(client);
        await PostAsync(client, 501, "/export");
        await PostAsync(client, 501, "/export");
        await using (var before = Open())
            Assert.Single(await before.Set<DiagnosticExportJob>().ToListAsync());
        using (var worker = ActivatorUtilities.CreateInstance<DiagnosticExportWorker>(host.Services))
        {
            await worker.StartAsync(default);
            await EventuallyAsync(async () =>
            {
                await using var db = Open();
                return await db.Set<DiagnosticDocument>().AnyAsync();
            });
            await worker.StopAsync(default);
        }
        using var restarted = Host();
        using var restartedClient = restarted.CreateClient();
        var sender = new ExportSender();
        await using (var attempt = restarted.Services.CreateAsyncScope())
        {
            var db = attempt.ServiceProvider.GetRequiredService<OwnDayDbContext>();
            var delivery = ActivatorUtilities.CreateInstance<TelegramOutboxDeliveryService>(attempt.ServiceProvider, sender);
            using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(10));
            var upload = delivery.DeliverDocumentsAsync(deadline.Token);
            try
            {
                await sender.Started.Task.WaitAsync(deadline.Token);
                await PostAsync(restartedClient, 502, "/version").WaitAsync(deadline.Token);
                await DeliverRepliesAsync(restarted.Services, sender, deadline.Token);
                Assert.Contains(sender.Messages, text => text.StartsWith("OwnDay ", StringComparison.Ordinal));
            }
            finally
            {
                sender.Resume.TrySetResult();
                await upload;
            }
            var pending = await db.TelegramOutboxMessages.SingleAsync(row => row.DocumentName != null);
            Assert.Equal(1, pending.AttemptCount);
            Assert.True(await db.Set<DiagnosticDocument>().AnyAsync());
            // Force a long backoff so the reply is tested independently of the wall clock.
            pending.NextAttemptAt = DateTime.UtcNow.AddMinutes(5);
            await db.SaveChangesAsync();
            await PostAsync(restartedClient, 503, "/version");
            await DeliverRepliesAsync(restarted.Services, sender, deadline.Token);
            Assert.Equal(2, sender.Messages.Count(text => text.StartsWith("OwnDay ", StringComparison.Ordinal)));
            pending.NextAttemptAt = DateTime.UtcNow.AddSeconds(-1);
            await db.SaveChangesAsync();
        }
        await using (var attempt = restarted.Services.CreateAsyncScope())
        {
            var delivery = ActivatorUtilities.CreateInstance<TelegramOutboxDeliveryService>(attempt.ServiceProvider, sender);
            await delivery.DeliverDocumentsAsync(default);
        }
        Assert.Equal(2, sender.Calls);
        Assert.Equal(Tester.Value, sender.ChatId);
        await using var after = Open();
        Assert.Empty(await after.Set<DiagnosticDocument>().ToListAsync());
        Assert.Equal(OutboxMessageStatus.Sent, (await after.TelegramOutboxMessages.SingleAsync(row => row.DocumentName != null)).Status);
    }

    private static async Task DeliverRepliesAsync(IServiceProvider services, ExportSender sender, CancellationToken token)
    {
        await using var scope = services.CreateAsyncScope();
        var delivery = ActivatorUtilities.CreateInstance<TelegramOutboxDeliveryService>(scope.ServiceProvider, sender);
        await delivery.DeliverBatchAsync(token);
    }

    [Fact]
    public async Task Post_ResetFencesBufferedEvents_AndOffStopsDetailedCapture()
    {
        using var host = Host();
        using var client = host.CreateClient();
        await AuthorizeAsync(client);
        var journal = host.Services.GetRequiredService<DiagnosticJournal>();
        var correlation = Guid.NewGuid();
        var stale = await journal.CaptureAsync(Tester, correlation, null, null, default);
        Assert.NotNull(stale);
        Assert.True(stale.Detailed);
        using (DiagnosticJournal.Enter(stale))
            journal.Write("learning", "stale_event");
        await using (var seed = Open())
        {
            seed.Add(Event(Guid.NewGuid(), Tester.Value, DateTime.UtcNow, correlation));
            await seed.SaveChangesAsync();
        }
        await PostAsync(client, 601, "/tester_reset");
        await CallbackAsync(client, 602, (await ReadButtonsAsync())[0]);
        await PostAsync(client, 603, "/tester_off");
        var fresh = await journal.CaptureAsync(Tester, correlation, null, null, default);
        Assert.NotNull(fresh);
        Assert.False(fresh.Detailed);
        Assert.NotEqual(stale.Generation, fresh.Generation);
        using (DiagnosticJournal.Enter(fresh))
            journal.Write("learning", "fresh_event", detail: () => new { text = "must not be recorded" });
        using var worker = ActivatorUtilities.CreateInstance<DiagnosticWriter>(host.Services);
        await worker.StartAsync(default);
        await EventuallyAsync(async () =>
        {
            await using var db = Open();
            return await db.Set<DiagnosticEvent>().AnyAsync(row => row.Code == "fresh_event");
        });
        await worker.StopAsync(default);
        await using var after = Open();
        var row = Assert.Single(await after.Set<DiagnosticEvent>().ToListAsync());
        Assert.Equal("fresh_event", row.Code);
        Assert.Equal("minimal", row.Detail);
        Assert.DoesNotContain("must not be recorded", row.Data);
    }

    [Fact]
    public async Task BuildAsync_OneSectionCannotBeRead_ReportsUnavailableAndPreservesOtherSections()
    {
        using var host = Host();
        using var client = host.CreateClient();
        await AuthorizeAsync(client);
        await using (var db = Open())
            await db.Database.ExecuteSqlRawAsync("ALTER TABLE learning_reviews RENAME TO unavailable_learning_reviews");
        await using var scope = host.Services.CreateAsyncScope();
        var reader = scope.ServiceProvider.GetRequiredService<DiagnosticExportReader>();
        using var cancelled = new CancellationTokenSource();
        await cancelled.CancelAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => reader.BuildAsync(Job(DiagnosticExportMode.Recent), cancelled.Token));
        var result = await reader.BuildAsync(Job(DiagnosticExportMode.Recent), default);
        using var json = JsonDocument.Parse(result.Bytes!);
        var root = json.RootElement;
        var sections = root.GetProperty("completeness").GetProperty("sections");
        Assert.Equal("unavailable", sections.GetProperty("reviewSchedules").GetProperty("status").GetString());
        Assert.Equal("section_read_failed", sections.GetProperty("reviewSchedules").GetProperty("code").GetString());
        Assert.Equal(JsonValueKind.Null, root.GetProperty("snapshot").GetProperty("knowledge").GetProperty("reviewSchedules").ValueKind);
        Assert.Equal("complete", sections.GetProperty("requests").GetProperty("status").GetString());
    }

    [Fact]
    public async Task BuildAsync_CommitDuringSnapshot_UsesOnePostgresSnapshot()
    {
        using var host = Host();
        using var client = host.CreateClient();
        await AuthorizeAsync(client);
        var concurrent = new ReadInterleaving(async token =>
        {
            await using var writer = Open();
            SeedLearning(writer, Tester, "committed after first snapshot read");
            await writer.SaveChangesAsync(token);
        });
        await using var db = new OwnDayDbContext(new DbContextOptionsBuilder<OwnDayDbContext>()
            .UseNpgsql(_connection).AddInterceptors(concurrent).Options);
        await using var scope = host.Services.CreateAsyncScope();
        var services = scope.ServiceProvider;
        var curriculum = new EfCurriculumStore(db);
        var tester = new TesterModeService(new EfTesterModeStore(db, curriculum), services.GetRequiredService<TesterModeOptions>());
        var reader = ActivatorUtilities.CreateInstance<DiagnosticExportReader>(services, db, tester, (ICurriculumStore)curriculum);
        var result = await reader.BuildAsync(Job(DiagnosticExportMode.Recent), default);
        Assert.True(concurrent.Ran);
        Assert.DoesNotContain("committed after first snapshot read", System.Text.Encoding.UTF8.GetString(result.Bytes!));
        using var json = JsonDocument.Parse(result.Bytes!);
        Assert.Equal("complete", json.RootElement.GetProperty("completeness").GetProperty("sections").GetProperty("programs")
            .GetProperty("status").GetString());
        await using var actual = Open();
        Assert.Single(await actual.Set<LearningProgram>().ToListAsync());
    }

    [Fact]
    public async Task ApplyAsync_CommitFails_RecordsUnknownWithoutClaimingSuccessfulChanges()
    {
        using var host = Host();
        using var client = host.CreateClient();
        await AuthorizeAsync(client);
        await PostAsync(client, 701, "Test the transaction");
        await using var setup = Open();
        var lease = await new EfLearningRequestStore(setup).ClaimAsync(TimeSpan.FromMinutes(2), default);
        Assert.NotNull(lease);
        var journal = host.Services.GetRequiredService<DiagnosticJournal>();
        var text = host.Services.GetRequiredService<DiagnosticText>();
        var context = await journal.CaptureAsync(Tester, lease.RequestId, lease.RequestId, lease.Attempt, default);
        Assert.NotNull(context);
        using (DiagnosticJournal.Enter(context))
        await using (var db = new OwnDayDbContext(new DbContextOptionsBuilder<OwnDayDbContext>()
            .UseNpgsql(_connection).AddInterceptors(new FailedCommit()).Options))
        {
            var store = new EfLearningRequestStore(db, journal, text);
            await Assert.ThrowsAsync<InvalidOperationException>(() => store.ApplyAsync(lease, (_, _) =>
            {
                db.Add(Skill.Create(Tester, "Proposed skill", "Must roll back"));
                return Task.FromResult(new LearningRequestCompletion("test"));
            }, default));
        }
        using var writer = ActivatorUtilities.CreateInstance<DiagnosticWriter>(host.Services);
        await writer.StartAsync(default);
        await EventuallyAsync(async () =>
        {
            await using var db = Open();
            return await db.Set<DiagnosticEvent>().AnyAsync(row => row.Code == "commit_outcome_unknown");
        });
        await writer.StopAsync(default);
        await using var saved = Open();
        Assert.False(await saved.Set<Skill>().AnyAsync());
        Assert.True(await saved.Set<DiagnosticEvent>().AnyAsync(row => row.Code == "state_change_proposed"));
        Assert.False(await saved.Set<DiagnosticEvent>().AnyAsync(row => row.Code == "state_change_committed"));
        Assert.Equal(LearningRequestStatus.Running, (await saved.Set<LearningRequest>().SingleAsync()).Status);
    }

    [Fact]
    public async Task Post_WhileAuthorizingAndRevoking_StoresAllowedTextOnlyAndPrunesExpiredHistory()
    {
        using var host = Host();
        using var client = host.CreateClient();
        await PostAsync(client, 801, "ordinary content");
        await AuthorizeAsync(client);
        await PostAsync(client, 802, "tester content");
        await PostAsync(client, 803, "password: integration-db-secret");
        await using (var seed = Open())
        {
            seed.Add(Event(Guid.NewGuid(), Tester.Value, DateTime.UtcNow.AddDays(-31), Guid.NewGuid(), "expired_event"));
            await seed.SaveChangesAsync();
        }
        using var writer = ActivatorUtilities.CreateInstance<DiagnosticWriter>(host.Services);
        await writer.StartAsync(default);
        await EventuallyAsync(async () =>
        {
            await using var db = Open();
            return await db.Set<DiagnosticEvent>().CountAsync(row => row.Code == "request_received") == 3 &&
                !await db.Set<DiagnosticEvent>().AnyAsync(row => row.Code == "expired_event");
        });
        await PostAsync(client, 804, "/tester_off");
        await PostAsync(client, 805, "after revocation content");
        await EventuallyAsync(async () =>
        {
            await using var db = Open();
            return await db.Set<DiagnosticEvent>().CountAsync(row => row.Code == "request_received") == 4;
        });
        await writer.StopAsync(default);
        await using var saved = Open();
        var payloads = string.Join('\n', await saved.Set<DiagnosticEvent>().Select(row => row.Data).ToArrayAsync());
        Assert.Contains("tester content", payloads);
        Assert.Contains("excluded", payloads);
        Assert.Contains("tester_unauthorized", payloads);
        Assert.DoesNotContain("ordinary content", payloads);
        Assert.DoesNotContain("integration-db-secret", payloads);
        Assert.DoesNotContain("after revocation content", payloads);
        Assert.DoesNotContain(TesterModeAuthorizationTests.Secret, payloads);
    }

    [Fact]
    public async Task WriteAsync_TransientJournalOutage_RetriesIndependentlyAndReplayDoesNotDuplicate()
    {
        using var host = Host();
        using var client = host.CreateClient();
        var outage = new RejectFirstJournalBatch();
        using var diagnostics = new ServiceCollection()
            .AddDbContext<OwnDayDbContext>(options => options.UseNpgsql(_connection).AddInterceptors(outage))
            .BuildServiceProvider();
        var journal = host.Services.GetRequiredService<DiagnosticJournal>();
        using var worker = new DiagnosticWriter(journal, diagnostics.GetRequiredService<IServiceScopeFactory>(),
            Options.Create(new DiagnosticOptions()), NullLogger<DiagnosticWriter>.Instance, TimeProvider.System);
        await worker.StartAsync(default);
        await PostAsync(client, 901, "accepted while the journal retries");
        await EventuallyAsync(async () =>
        {
            await using var db = Open();
            return await db.Set<DiagnosticEvent>().AnyAsync(row => row.Code == "request_queued");
        });
        await worker.StopAsync(default);
        await using var saved = Open();
        var request = await saved.Set<LearningRequest>().SingleAsync();
        Assert.Equal(LearningRequestStatus.Ready, request.Status);
        var queued = await saved.Set<DiagnosticEvent>().Where(row => row.Code == "request_queued").ToArrayAsync();
        Assert.Single(queued);
        Assert.True(await worker.WriteAsync(Tester.Value, queued, default));
        Assert.Equal(1, await saved.Set<DiagnosticEvent>().CountAsync(row => row.Code == "request_queued"));
    }

    [Fact]
    public async Task BuildAsync_LastAfterFailedReceipt_SelectsCommittedUpdate()
    {
        using var host = Host();
        using var client = host.CreateClient();
        await AuthorizeAsync(client);
        await PostAsync(client, 900, "/version");
        host.Services.GetRequiredService<IOptions<LearningRequestProcessingOptions>>().Value.AcceptancePaused = true;
        await TesterModeAuthorizationTests.PostAsync(client, 901, "Unaccepted learning request",
            status: System.Net.HttpStatusCode.InternalServerError);

        var journal = host.Services.GetRequiredService<DiagnosticJournal>();
        var events = new List<DiagnosticEvent>();
        while (journal.Reader.TryRead(out var row)) events.Add(row);
        var failed = Assert.Single(events, row => row.Code == "ingress_failed");
        using var writer = ActivatorUtilities.CreateInstance<DiagnosticWriter>(host.Services);
        Assert.True(await writer.WriteAsync(Tester.Value, [.. events], default));

        await using var scope = host.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<OwnDayDbContext>();
        var accepted = await db.ProcessedTelegramUpdates.SingleAsync(row => row.UpdateId == 900);
        Assert.False(await db.ProcessedTelegramUpdates.AnyAsync(row => row.UpdateId == 901));
        var result = await scope.ServiceProvider.GetRequiredService<DiagnosticExportReader>()
            .BuildAsync(Job(DiagnosticExportMode.Last), default);
        using var json = JsonDocument.Parse(result.Bytes!);
        var metadata = json.RootElement.GetProperty("metadata");
        Assert.Equal(accepted.DiagnosticCorrelationId, metadata.GetProperty("correlationId").GetGuid());
        Assert.Null(metadata.GetProperty("requestId").GetString());
        Assert.DoesNotContain(json.RootElement.GetProperty("timeline").EnumerateArray(),
            row => row.GetProperty("correlationId").GetGuid() == failed.CorrelationId);
    }

    [Fact]
    public async Task Post_FailedReceiptAndRedelivery_RetainsOneCorrelationAcrossAttempts()
    {
        using var host = Host();
        using var client = host.CreateClient();
        var processing = host.Services.GetRequiredService<IOptions<LearningRequestProcessingOptions>>().Value;
        processing.AcceptancePaused = true;
        await TesterModeAuthorizationTests.PostAsync(client, 902, "Retry the same Telegram update",
            status: System.Net.HttpStatusCode.InternalServerError);
        processing.AcceptancePaused = false;
        await PostAsync(client, 902, "Retry the same Telegram update");

        await using var db = Open();
        var request = await db.Set<LearningRequest>().SingleAsync();
        var reader = host.Services.GetRequiredService<DiagnosticJournal>().Reader;
        var events = new List<DiagnosticEvent>();
        while (reader.TryRead(out var row)) events.Add(row);
        Assert.Single(events, row => row.Code == "ingress_failed");
        Assert.Single(events, row => row.Code == "request_queued");
        Assert.Equal(2, events.Count(row => row.Code == "request_received"));
        Assert.All(events, row => Assert.Equal(request.Id, row.CorrelationId));
    }

    private static DiagnosticExportJob Job(DiagnosticExportMode mode) =>
        new() { Mode = mode, OwnerId = Tester.Value, ReceivedAt = DateTime.UtcNow };

    private static DiagnosticEvent Event(Guid id, long owner, DateTime occurredAt, Guid request, string code = "test") =>
        new(id, owner, Guid.Empty, occurredAt, "learning", code, "info", request, request, null, null, 1, "minimal", "{}");

    private static async Task EventuallyAsync(Func<Task<bool>> predicate)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        while (!await predicate()) await Task.Delay(25, timeout.Token);
    }

    private sealed class ExportSender : ITelegramMessageSender
    {
        public TaskCompletionSource Started { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource Resume { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public List<string> Messages { get; } = [];
        public int Calls { get; private set; }
        public long ChatId { get; private set; }

        public Task SendMessageAsync(long chatId, string text, string? replyMarkupJson, CancellationToken cancellationToken = default)
        {
            Messages.Add(text);
            return Task.CompletedTask;
        }

        public async Task SendDocumentAsync(long chatId, Stream content, string name, CancellationToken cancellationToken)
        {
            Calls++;
            ChatId = chatId;
            Assert.Equal("ownday-diagnostics.zip", name);
            var header = new byte[2];
            await content.ReadExactlyAsync(header, cancellationToken);
            Assert.Equal(new byte[] { 0x50, 0x4b }, header);
            if (Calls == 1)
            {
                Started.SetResult();
                await Resume.Task.WaitAsync(cancellationToken);
                throw new HttpRequestException();
            }
        }
    }

    private sealed class FailedCommit : DbTransactionInterceptor
    {
        public override ValueTask<InterceptionResult> TransactionCommittingAsync(DbTransaction transaction, TransactionEventData eventData,
            InterceptionResult result, CancellationToken cancellationToken = default) =>
            throw new InvalidOperationException("Synthetic commit failure.");
    }

    private sealed class ReadInterleaving(Func<CancellationToken, Task> write) : DbCommandInterceptor
    {
        public bool Ran { get; private set; }

        public override async ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(DbCommand command, CommandEventData eventData,
            InterceptionResult<DbDataReader> result, CancellationToken cancellationToken = default)
        {
            if (!Ran && command.CommandText.Contains("learning_contexts", StringComparison.Ordinal))
            {
                Ran = true;
                await write(cancellationToken);
            }
            return result;
        }
    }

    private sealed class RejectFirstJournalBatch : DbCommandInterceptor
    {
        private int _attempts;

        public override ValueTask<InterceptionResult<int>> NonQueryExecutingAsync(DbCommand command, CommandEventData eventData,
            InterceptionResult<int> result, CancellationToken cancellationToken = default)
        {
            if (command.CommandText.Contains("INSERT INTO diagnostic_events", StringComparison.Ordinal) &&
                Interlocked.Increment(ref _attempts) == 1)
                throw new NpgsqlException("Synthetic transient connection loss.", new IOException());
            return ValueTask.FromResult(result);
        }
    }
}
