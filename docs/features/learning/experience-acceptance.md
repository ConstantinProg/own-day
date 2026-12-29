# Learning experience acceptance

The deterministic E1 tests run the complete and skipped diagnostic paths through
the webhook, PostgreSQL, actual hosted learning worker and actual hosted outbox
worker. Outbound Telegram delivery and provider operations are recording fakes.
Host stop/start, source redelivery, in-flight provider cancellation and saved help
are checked without relying on a manually invoked processor.

Natural controls include “помощь”, “что дальше”, “пауза”, “Мне пора, продолжим
позже” and “Продолжим”. Navigation help shows the saved material, latest actual
explanation and unchanged question; it does not assess or generate a new Lesson.
Legacy commands remain available. Independent mastery is not claimed by recap.

For ordinary tests configure `OWNDAY_TEST_POSTGRES_CONNECTION` to an isolated
PostgreSQL 18 database and run the integration project. The fixtures clear
the pool for each disposable schema, so default pooling and the CI setting
`Pooling=false` are both supported. Leave external opt-ins unset. See the
[behavioral protocol](../../../evaluation/learning/behavioral-acceptance.md)
for full regression, accessibility and expert review instructions.

## Explicit paid smoke

Set these only in the test process runtime environment, never commit credentials:

- `OWNDAY_RUN_LEARNING_SMOKE=1`
- `OPENAI_API_KEY`: non-production OpenAI test-account key.
- `OWNDAY_TEST_POSTGRES_CONNECTION`: isolated test database.
- `OWNDAY_LEARNING_SMOKE_CASE_CAP_USD`: invariant decimal, USD 0.01–0.50 per case.
- `OWNDAY_LEARNING_SMOKE_INPUT_RATE`, `OWNDAY_LEARNING_SMOKE_CACHED_RATE`,
  `OWNDAY_LEARNING_SMOKE_OUTPUT_RATE`: explicitly verified model price snapshot in
  USD per million tokens, including cached input rate.

Run `dotnet test tests/OwnDay.IntegrationTests/OwnDay.IntegrationTests.csproj
--configuration Release --filter Category=LearningLiveSmoke` after building.
There are four independently isolated cases, so the suite admission cap is four
times the supplied per-case cap, at most USD 2.00. A cap below the conservative provider
reservation will reject admission before the network; choose a sufficient bounded
cap using the current price snapshot. This ledger limit is not an account-level
invoice guarantee and does not account for unrelated API traffic.

The smoke uses the current configured model and the supplied price for
`gpt-6-luna`; keep model and price snapshot consistent. Each case admits at most
four calls, one physical attempt per provider step, 30-second provider timeout and
bounded request polling. It fails on missing usage/cost, an uncompleted journey,
lost question/help or budget rejection. It never sends a real Telegram message.
The resulting test schemas are cleaned up, so export approved anonymized ledger
metadata before using this harness as a retained evaluation record; ordinary CI
does not persist pedagogical claims or a quality report.

## Deferred manual and pilot gates

After implementation, record Windows/Telegram Desktop/NVDA versions and pass/fail
for complete/skip journeys, reading order, English pronunciation, text alternatives,
focus, explanation/question return, pause/restart/resume and explicit note capture.
Use no production data. Missing manual/live results remain visible release gates.
Two final-assessment cases use the same gate to check that a generated task
requires application in market mechanics or TypeScript. They verify a structured
open question with observable requirements and a recorded cost. Reviewers
still need to judge whether each requirement addresses the goal and whether the
scenario supplies enough information without giving the answer away.

False Answer/Clarify rates and pedagogical quality need held-out/expert evaluation;
passing fake tests or this small live smoke does not establish effectiveness or CEFR.

## Adaptive flow acceptance

The deterministic journeys start from a beginner's market-mechanics goal and a
C# developer's TypeScript goal. Each records one plan, three generations and
three assessments. The first two assessments credit route topics. The third
requires independent evidence for the practical goal. Tests also cover a restarted
worker, a duplicate update, a failed continuation, an obsolete button, an
assisted final answer and a separate scheduled review.

For manual acceptance, complete both journeys on a test bot. Give a partial
answer and supplement it, ask a follow-up question, request a hint, and then
solve a fresh case independently. Check that the progress report only confirms
the goal after the independent case. Revisit the skills when their existing
reviews are due. Use Telegram Desktop with NVDA to check the option letters,
selection state, focus and typed alternatives, including after a restart.
Record provider call counts and stage durations from the anonymized export
when comparing real runs.
