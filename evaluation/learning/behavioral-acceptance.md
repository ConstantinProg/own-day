# Behavioral acceptance

## Offline

Use .NET 10 runtime and a compatible SDK. Supply OWNDAY_TEST_POSTGRES_CONNECTION
for a disposable PostgreSQL 18 database with permission to create schemas. Default
pooling is supported. Keep live opt-ins unset. Run from repository root.

```powershell
dotnet restore OwnDay.slnx
dotnet build OwnDay.slnx -c Release --no-restore
dotnet test OwnDay.slnx -c Release --no-build
```

LearningDialogueServiceTests runs golden-v1.json with controlled intent proposals.
Use the [audit log](../../docs/reviews/behavioral-audit-remediation.md) for the other
filters, including replay, failure handling and the provider spy. Classifier call
counts here describe control flow. They cannot establish real intent accuracy.

## External verification required

Run [approved smoke only](../../docs/features/learning/experience-acceptance.md#explicit-paid-smoke)
after confirming account, model availability, prices and a total budget. Enforce
the per-case admission cap, four calls, one physical attempt and 30 s timeout
from OpenAILearningExperienceSmokeTests. Do not retry unknown outcomes manually.
Record actual response model, Git SHA, provider step version, prompt hash and
price snapshot before destroying the test fixture. Stop if any differs from
approval. The smoke covers English and final application, not every held-out row.
Assess [held-out cases](held-out-behavior.md) separately in an authorized test
bot with explicit case, call, time and spend limits and the existing ledger.

Record one row per turn with pseudonymous case ID, locale, scenario, expected and
observed intent, assessment, assistance, required versus covered tasks, hint
leakage, inappropriate clarification, elapsed time, logical and physical calls,
token counts, charged amount, failure and recovery outcome. Two reviewers
independently mark factual correctness, relevance, sufficiency and novelty with
evidence. Adjudicate discrepancies. Report numerator and denominator for each
intent, false accept among incorrect answers, false reject among correct ones,
unnecessary clarifications and successful recovery. Separate assisted outcomes,
unresolved cases, turns to completion and totals by model and language. Publish
raw sample sizes and ranges for small groups. Compare p50/p95 only for sufficient
comparable samples. Do not infer retention without a later session.

## Telegram Desktop and NVDA

Record versions, locale, date, case, expected and heard output, keyboard steps,
focus after each update, pass/fail and issues. With speech and keyboard alone,
read theory, ask for more detail and an example, then ask why. Check unchanged
question and short option labels against full text. Select and deselect multiple
options, submit, repeat by letters or numbers. Try a partial answer, help,
an appeal with a reason, a format change and the old button. Try pause, cancel,
resume and restart with the question open. Verify reminder, deferred review
and notification focus. Repeat all actions using text alone.

Use an isolated authorized private chat. Enable Tester Mode with /tester,
enter the code privately, verify /tester_status, reproduce one case and request
/export last followed by /export recent and /export, waiting for each delivery.
Use /tester_off afterwards. Keep files private and follow the
[retention and redaction rules](../../docs/features/diagnostics.md).
Join receipt, dialogue_interpreted, format_change_proposed and
answer_followup_proposed by request and lesson IDs. Confirm committed changes
against the lesson and evidence snapshot. Reconstruct recovery using ordered
skill evidence, assistance, rubric fingerprints and revisions. Mark missing or
redacted evidence as unknown.

## Routing gate

Repository defaults use one model. LearningRequestProcessingOptions allows three
request attempts and two provider attempts with a 75 s timeout. Runtime overrides
and actual account limits need separate verification. Preserve admission before
provider calls, ambiguity fallback, checkpoint reuse and unknown-outcome guards.
Compare fast intent, standard teaching and expert assessment candidates on the
same cases, ledger totals and recovery behavior. Require reviewed model IDs,
supported settings, verified rates, baseline and agreed quality thresholds
before enabling routing. Phase 6 M15, M16 and M17 stay blocked pending those
decisions, external accessibility review and pilot evidence.
