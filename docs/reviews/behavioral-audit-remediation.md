# Behavioral audit remediation

## M00 - OwnDay 0.6.0

2026-12-29. main dd5286f7f2bfc287fc584c9afa25b932803abd5c -> fix/behavioral-audit.
The Dec 29 M00-M08 plan matches this SHA. Working plan.md is an older M1-M7 plan.
Excluded existing plan.md, deploy workflow, GITHUB_SECRETS.md and deploy/production/.
SDK 11.0.101, net10.0, disposable postgres:18 on loopback 55489 via OWNDAY_TEST_POSTGRES_CONNECTION.
dotnet restore OwnDay.slnx and dotnet build OwnDay.slnx -c Release --no-restore passed without warnings.
Test command throughout is dotnet test OwnDay.slnx -c Release --no-build unless specified.
Use hosted PostgreSQL fixtures and controlled generation, classification, grading and replay.
Keep LearningRequestRunner fences, provider checkpoints, ledger, outbox, legacy commands,
retention and historical payloads intact. No live services.

### Initial evidence and checks planned against Phase 6 FR-03 through FR-13

| ID | Source observation | Acceptance probe |
|---|---|---|
|BD-04/05, BR-01|LearningDialogueService checks pending choices and returning recap before dispatch|G03/04/13 pause, late answer, ambiguous English imperative|
|BD-03, BR-02|Natural appeal passes raw reason to AssessmentReviewService token parser|G05 owner, version, duplicate and disputed evidence|
|BD-02, BR-05|LearningService.Format forces IncludeTheory false. AdaptiveTeaching compares exact normalized fingerprints|G06/14 replacement B, reject exact repeats, expert paraphrase pairs|
|BD-01, BR-07|LearnerSkillState.Evaluate aggregates all negatives|G01/02 fresh independent evidence versus assistance, preserve review history|
|BD-06/07/08|LearningService uses constant ExplainAsync request, unscoped generation and single snapshot|G07/08 inspect teacher inputs across lessons, reset and restart|
|BR-03/04/06|Structured rubric and final route marker alone cannot prove semantic quality or language coverage|G09/10 invalid key, unseen applied task, multilingual golden-v1|
|BR-08|Hosted fakes cannot evaluate live routing or accessibility|G11/12 replay and denial tests, separate external protocol|

Risks are hypotheses pending checks. No change to production behavior here.
Baseline unit 944 passed, 1 skipped. Integration 203 passed, 3 skipped,
372 failed with PostgreSQL 53300 (per-schema pools exhausted 100 connections).
Recheck running with Pooling=false on unchanged binaries. Use this setting below.
M00 Completed for baseline inventory. No product failure inferred from 53300.

6ad590b post-commit review checked SHA, scope and failure counts against logs. No findings.

## Separate PostgreSQL test reliability task

Reproduced 53300 with default pooling. Disposable PostgresTestPool clears only the
unique Search Path pool after use in 24 fixtures. Two other fixtures already clear it.
Shared admin connections and the explicit observability pool remain unchanged.
Release integration filter FullyQualifiedName~PostgresTestPoolTests passed 1/1.
Backend PID changed on reopening the cleared pool and stayed stable in the other pool.
Full pooled run started with default PostgreSQL connection limit and no Pooling override.

8951693 review verified schema keys including timezone, teardown ordering and no global clears.
No significant findings. Later runs use default pooling.

## M01 - Completed

BD-04/05, BR-01 reproduced in four OpenImperative unit and two FirstPauseAfterEnd
hosted cases before changes. LearningDialogueService now handles interruption and
bound replacement input, separates pause/help/cancel from activity, and offers
text or buttons for ambiguous stop/continue. Keep the existing late-answer recap
and original durable request. A late submission still requires resubmission because
the session boundary alone does not establish intent. No automatic grading.
DiagnosticHelp guards non-answers. Release filter Dialogue passed 92, hosted
FirstPauseAfterEnd and SessionEndsAndExpires passed 3 including restart and late answer
(in a run with one expected M02 failure). Broader linguistic coverage remains external.

208eaac review found unrecognized menu text could be graded or create a nested
prompt with an unusable original binding. Restrict replacement to explicit /answer
or an existing recognized choice. Dialogue passed 93 including the new regression.

Baseline rerun Pooling=false on original binaries passed 944 unit and 575 integration
with 1 and 3 external skips. Default pooled run with first dialogue edits and
PostgresTestPool passed 575 integration, 3 skipped, 2 dialogue failures, zero 53300.
0fba950 review clean. Its restart fix passed AmbiguousInputAcrossRestart.
Second failure showed DiagnosticUncertainty already models self-report without credit.
Restore that path and recognize English uncertainty. Release DiagnosticInput,
SubjectDiagnostic, AmbiguousInputAcrossRestart and PostgresTestPoolTests passed 11 unit
and 12 integration. Both pooled failures covered.

95dbf5d review confirmed self-report and help remain separate, no findings.

## M02 - Completed

BD-03 reproduced by checking the actual revision argument (a later technical
command had masked the rejected natural appeal). AssessmentReviewService accepts
a reference from the immediately preceding completed request in the same chat,
or matches the rubric operation ID. Otherwise reopen /learn_assessment.
Binding concerns committed reply intent, not verified delivery or reading.
BR-02 second provider assessment remains correlated. Preserve stage strings for replay,
label provenance in Telegram. AppealVerifies passed all 3 hosted variants including
raw command, natural with and without details, rollback, replay, owner and version checks.

02954b6 review checked source ordering, version, user, rollback and payload scope. No material findings.

## M03 - Completed

BD-02 hosted QuestionAndFormatChange failed on absent theory then passed with the
changed material preceding the question. Same theory stays suppressed. Existing
domain replacement copies scope and finishes the old question after generation.
AdaptiveTeachingTests passed 26. BR-05 measured 2 normalized duplicates detected,
one paraphrase undetected, one distinct accepted. Do not equate semantic similarity
with identity. Expert paraphrase checks remain external.
M03 review checked ordering and preservation of old lessons. No findings.

## M04 design before implementation

Keep lifetime counts. Evaluate distinct lessons chronologically by UTC ObservedAt and
LessonId, grouping simultaneous setbacks conservatively. A fresh negative or conflict
requires complete independent U x2, A and delayed R strictly after it. Exclude prior
rubric question fingerprints and repeated independent answers. A conflict is
never itself a success. Reset the difficulty counter after that complete set.
Example --U U A R becomes Demonstrated with two historical negatives, then one
new error is Conflicting without repeated difficulty. Legacy -+++ stays Conflicting.
No schema, coverage, goal or review deadline mutation.

e9dfb71 reviewed. M04 Completed for BD-01. G01 failed Conflicting before change,
then Learning filter passed 473 unit, 1 external skip. ExerciseRubricTests covers
recovery, new error, repeated difficulty, duplicate and reversed input. BR-07
recommendations remain hypotheses. Existing AdaptiveTeaching reads the derived
RepeatedDifficulty flag. Old payloads default to historical counts.

db54721 review verified strict later timestamps, historical totals, legacy fallback and deduplication.

## M05 - Completed

BD-06/07/08. PracticeExplanationAcrossRestart observed the generic request,
and both final-assessment variants saw a null profile. Added scoped generation,
selection by owned evidence or shared link, practice-aware EF signals, and common
explanation preferences. Two non-solution pairs, up to 300 + 700 characters per
pair plus ellipses, come from the same lesson. Completed concept replies do not
alter credit. No new provider step. New context changes the input fingerprint.
Unchanged fingerprints replay as before. Changed pending inputs fail closed via
StaleLearningPreparationException. Drain pending work before upgrade.
Release filters on choice, review flow, dialogue, personalization, final application,
session and service tests passed 107 unit and 8 PostgreSQL. LearningProviderSessionTests
then passed 6 including completed lesson history. Semantic usefulness is external.

0831b5e review found missing context when a same-transaction follow-up depends
on unsaved evidence. Six review and choice tests passed, then the new
SkillProgram_Uncommitted regression failed. Check tracked owned evidence first.
Four PostgreSQL cases passed including the new check before and after SaveChanges.

7efad07 review confirmed owned local evidence and database fallback. No findings.

## M06 - Completed offline

BR-03/04/06. LinkGoalAssessment accepted a duplicated task separated by extra
spaces. Reject it at new final binding without changing the historical reader.
Three supported English goal variants missed authored routing. Normalize spaces
and recognize explicit work email requests. Technical English and B1 speaking
remain in general planning. No universal CEFR claim. Four red tests then 99 unit
and 6 hosted passed (EnglishDiagnostic, ExerciseRubric, OpenAILessonTeacherTests,
ChoiceExerciseTests, GoalThroughFinalApplication and FinalAssessment_ConfirmsGoal).
G09/G10 held-out labels in evaluation/learning/held-out-behavior.md.
Application type, task uniqueness and independence are enforceable. A semantically
narrow case with a plausible rubric may still pass. External verification required.

afe110b review checked historical compatibility, English scope and reference answers. No findings.

## M07 - Completed offline

GoldenDialogueCases passed with 36 cases. Diagnostic export regression failed
on missing skillId. Added scope and replacement IDs to proposal metadata, no
additional learner text. GoldenDialogueCases, AssessedAnswerWithFailedContinuation,
QuestionAndFormatChange and PostgresTestPoolTests passed 1 unit and 3 hosted.
See evaluation/learning/behavioral-acceptance.md for repeatable commands and
external gates. Model policy, paid calls, real Telegram and NVDA remain external.

8ba7508 review confirmed existing diagnostic permissions, proposal labels and
no new raw content. Smoke configuration matches the bounded protocol.

## M08 - Integrated review

The complete diff from dd5286f through 8ba7508 exposed a cross-feature gap.
The two final assessment fixtures retrieved a route grade. EfAssessmentReviewStore
ignored PracticeProgramId. Fixing scope also exposed tied timestamps in the
fixed-clock fixture. Seed older route evidence one day earlier, and independently
verify the tied case. That regression failed because UUID ordering guessed an
attempt. Read at most two owner-scoped rows and request explicit selection on
a tie. Keep final lessons excluded as sources for ordinary practice.
Release filters FinalAssessment_ConfirmsGoal, SimultaneousAssessments and
AppealVerifies passed all six PostgreSQL cases after the changes.

50b4edd review confirmed the bounded query keeps ownership filters and explicit
attempt selection. No further assessment findings.

### Separate PostgreSQL fixture follow-up

With pooling enabled the pre-review run passed 969 unit (one skipped) and
581 integration with three skips and one failure. SaveStep_LeaseExpiresDuringWrite
received no lease before the rollback exercise. With the Learning fixture using
database time, 12 focused checks passed. The next run passed 969 unit and 582
integration with the same four skips and one different failure.
ProcessJobAsync_ResultAlreadySaved hit the analysis time-order invariant.
Both fixtures mixed PostgreSQL timestamp checks and host timestamps. The precise
clock offsets at failure were not captured. Use clock_timestamp() on the same
database for immediate eligibility and completion. Assert that a lease exists
before checking expiry. Production clocks, retries and assertions are unchanged
apart from the additional test assertion. PostgresInboxAnalysisJobTests,
PostgresLearningWorkerTests, SaveStep_LeaseExpiresDuringWrite and PostgresTestPoolTests
passed 47/47 in Release with default pooling on a new PostgreSQL 18 instance.

15900cd review checked all changed setup paths and cancellation propagation.
The additional queries run only in test fixtures. Time bounds, lease expiration,
rollback checks and production connection management remain intact.

### Final traceability

Paths below use A for src/OwnDay.Application, D for src/OwnDay.Domain,
I for src/OwnDay.Infrastructure, U for tests/OwnDay.UnitTests and T for
tests/OwnDay.IntegrationTests. File names omit .cs. All eight defects reproduced
in the specific scenarios above. Risk reductions apply to tested cases only.

| ID and status | Code and evidence | Reviewed commits |
|---|---|---|
| BD-01 fixed, BR-07 mitigated, G01/02 | D/Learning/LearningEvidence, U/Learning/ExerciseRubricTests. Recovery preserves lifetime evidence. Long-term outcomes need follow-up. | db54721 |
| BD-02 fixed, BR-05 open for paraphrases, G06/14 | A/Learning/LearningService.Format, T/Telegram/PostgresLearningTelegramUiTests, U/Learning/AdaptiveTeachingTests. Review semantic novelty on held-out pairs. | e9dfb71 |
| BD-03 fixed, BR-02 mitigated, G05 | A/Learning/AssessmentReviewService, I/Persistence/EfAssessmentReviewStore, T/Telegram/PostgresAssessmentReviewTests and PostgresGoalAssessmentTests. Same-provider errors can correlate. Require human adjudication to evaluate accuracy. | 02954b6, 50b4edd |
| BD-04/05 fixed, BR-01 mitigated, G03/04/13 | A/Dialogue/LearningDialogueService, U/Dialogue/LearningDialogueServiceTests, T/Telegram/PostgresLearningSessionTests. Measure remaining ambiguous intents on real multilingual turns. | 208eaac, 0fba950, 95dbf5d |
| BD-06/07/08 fixed, G07/08 | A/Learning/LearningService, A/Learning/Requests/LearningProviderSession, I/Persistence/EfLessonStore, U/Learning/LearningProviderSessionTests, T/Telegram/PostgresScopedLearningPreferencesTests. Expert review needed for usefulness. | 0831b5e, 7efad07 |
| BR-03/04 mitigated structurally, G09/10 | D/Learning/Lesson, U/Learning/ExerciseRubricTests, T/Telegram/PostgresGoalAssessmentTests. Check key correctness and goal coverage independently. | afe110b |
| BR-06 mitigated for explicit goals, G09/10 | A/Learning/EnglishLearningContent, U/Learning/EnglishDiagnosticTests. Measure recall and false routing on unseen goals. | afe110b |
| BR-08 external verification required, G11/12 | I/Learning/LearningRequestRunner, T/Telegram/PostgresDiagnosticExportTests, PostgresLearningProviderTests and PostgresLearningRecoveryTests. Offline evidence covers selected failure paths. Actual model tiers, live cost, Telegram and NVDA remain unverified. | 8ba7508 |

Baseline 6ad590b and isolated PostgreSQL changes 8951693 and 15900cd are
reviewed above. The integrated review from dd5286f through 15900cd covered
dialogue priority, owner and version checks, lesson scope, immutable questions,
evidence and review scheduling, checkpoint reuse, transactional outbox, diagnostics
and Telegram alternatives. No further material issue found after 50b4edd.
Dependency direction is unchanged. No migration or new external call is required.
Pending provider work must drain before rollout because the explanation inputs
can change. External gates remain open under the
[acceptance protocol](../../evaluation/learning/behavioral-acceptance.md)
and [held-out cases](../../evaluation/learning/held-out-behavior.md).

### Final Release run

Disposable postgres:18 on 127.0.0.1 port 55489 with default pooling and
OWNDAY_RUN_LEARNING_SMOKE=0. No test exclusion filter on the final command.

```powershell
dotnet restore OwnDay.slnx
dotnet build OwnDay.slnx -c Release --no-restore
dotnet test tests/OwnDay.IntegrationTests/OwnDay.IntegrationTests.csproj -c Release --no-build --filter "FullyQualifiedName~PostgresInboxAnalysisJobTests|FullyQualifiedName~PostgresLearningWorkerTests|FullyQualifiedName~SaveStep_LeaseExpiresDuringWrite|FullyQualifiedName~PostgresTestPoolTests"
dotnet test OwnDay.slnx -c Release --no-build
```

Restore and build passed with zero warnings and errors. The separate 47 checks
overlap the full suite. External skips were MOEX settlement code verification,
OpenAI Inbox structured output, live English experience and live final assessment.

| Suite | Passed | Failed | Skipped |
|---|---:|---:|---:|
| Unit | 969 | 0 | 1 |
| Integration | 583 | 0 | 3 |
| Total | 1552 | 0 | 4 |

Full integration duration was 12 min 11 s. No 53300 occurred.
M08 completed for available offline verification. Manual and live gates remain open.
