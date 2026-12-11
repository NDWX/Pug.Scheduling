# Pug.Scheduling — Design Decisions

Decision log for the scheduled-report-generation initiative (approved plan:
`~/.claude/plans/consider-the-following-requirements-rustling-eagle.md`). Each entry records the
decision and the reasoning, so work can resume without the original conversation.

## Context

Customers of the user's .NET microservice SaaS want reports generated on a schedule and emailed.
On-demand report generation already exists in the SaaS. Agreed shape (2026-08-19/20):

- **Hybrid landing**: generic scheduling (`Pug.Scheduling`, this repo) and generic report
  definition/configuration (`Pug.ReportConfigurations`, Phase 2, not yet started) as reusable
  Pug.* NuGet packages; report rendering, the `ScheduledReportJobHandler`, and email sending stay
  app-specific in the SaaS.
- **No `Pug.Courier`**: a standalone delivery framework was explicitly rejected — `IEmailSender`
  is an abstraction in the same domain as `ScheduledReportJobHandler` (email dispatch is that
  handler's concern). MailKit SMTP is the intended v1 implementation.
- **Report model**: static catalog + user criteria now (`ReportDefinition` with JSON-Schema
  `ParameterSchema`, kind-versioned opaque `Specification` — `native/1` now, `designer/1` later);
  forward-compatible with a user-facing designer.

## D1 — Own DB-backed scheduler; Quartz.NET / Hangfire rejected

Schedules must carry tenant (`Domain`), owner principal, and arbitrary metadata as first-class,
queryable data. In Quartz these live in unqueryable `JobDataMap` blobs, forcing a parallel app
table (two sources of truth), and Quartz cannot be decomposed into the ecosystem's
`Models/Abstractions/Data.*/WebApi/Client` package shape. The claiming/misfire/retry core is
small and fully testable; `Pug.Corea.FetchWorker` proves the worker pattern in-ecosystem.

## D2 — Composed entity model over a single `schedule` table

`ScheduleInfo { Identifier, Definition, Owner, State, ExecutionLease, Registration, LastUpdate }`
(user-specified composition). `Definition` = user-authored (domain, name, jobType, payload JSON,
recurrence, policies); `State` = scheduler-maintained (enabled, paused, nextRun, runRequested,
attempt, lastRun summary); `Registration`/`LastUpdate` are Pug.Effable `ActionContext<Reference>`
(Corea `RepositoryInfo` precedent). One `schedule` table whose column groups map 1:1 to the model
sections — user explicitly kept state in the same table ("nothing wrong with that") but wanted
the model sectioned.

## D3 — Owner is not part of the Definition (user directive)

`Owner : Reference` sits on `ScheduleInfo`; `RegisterAsync( definition, owner = null )` defaults
it to the current security principal. Immutable thereafter (not updatable because it simply is
not in the definition). Owner rule (`SchedulerBase.IsCurrentUser`): matches only
`Owner.Type == "USER" && Owner.Identifier == CurrentUserIdentifier` (user tightened the Type
check). The rule covers **creating one's own schedules** (no ACL grant needed) and view/modify/
delete of owned schedules; registering on behalf of another principal requires the CREATE_ON_BEHALF grant (D26);
all other access falls through to Pug.Authorized ACLs with domain-qualified `NounQualifier`.
Amended (#32): the `LIST` exemption follows the same owner rule (the owner filter is `{ USER, caller }`), and the owner filter matches type and identifier.
Security constants (`SecurityObjectTypes`, `SecurityOperations`) live in **Abstractions** — user
overrode the Corea precedent (core project): consumer-usable constants belong with abstractions.

## D4 — Role separation: IScheduler configures, IExecutionCoordinator executes

`IScheduler` is configuration/observation only — run-now never executes anything, it raises the
`RunRequested` marker (originally `IDataSession.RequestRunAsync`, which also moved `NextRun`; D10 and
D23: the marker never moves `NextRun`). Resume only lifts the
pause; elapsed occurrences are evaluated against the misfire policy by the coordinator at claim.

## D5 — Workers never touch the data backend (user directive)

Regardless of hosting model, workers poll/claim/heartbeat/report exclusively through
`IExecutionCoordinator`:

```csharp
Task<ClaimedJob> ClaimDueJobAsync( string claimant, int worker, string jobType ); // null = none due
Task<bool> RenewClaimAsync( string run, string claimant, int worker );
Task<bool> AbandonClaimAsync( string run, string claimant, int worker );  // D27
Task ReportCompletionAsync( string run, string claimant, int worker, string result, JobOutcome outcome );
```

`ClaimedJob { Context, Timeout, ClaimExpiry }`. A claim returns **one** job (the worker runs one
at a time; a batch claim let one slow job idle the rest of the batch); `jobType` null means any
type. Caller identity (`claimant`, `worker`) is D16's. Due-ness, claim semantics, misfire, retry,
and next-occurrence computation are all invisible to workers. An externally hosted worker binds
the same interface to a transport client (D17). The schedule store's
`GetDueSchedulesAsync( dueBy, jobType, maximumSchedules )` is a plain read — concurrent
coordinators race for leases. The coordinator reads a window of
`ExecutionCoordinatorOptions.ClaimCandidates` (default 10) due schedules and returns the first
whose lease it acquires and that is not disposed of (misfire SKIP, stale read): losing the race for
the oldest due schedule moves on to the next instead of coming back empty while work is due. The
job-type filter is a separate SQL statement, not `@jobType is null or …` (an untyped null
parameter is rejected by Npgsql), served by the schema-v2 partial index
`ixScheduleJobTypeDue on schedule(jobType, nextRun)`.

**Amended (#10, D23/D25):** the store read is now `GetDueCandidatesAsync( now, holder, jobType, max )`,
a coarse pre-filter that returns identifiers; exclusivity is the schedule row's lock, not a lease
race, and the candidate loop isolates failures (D23). "One job at a time" is "one *attended* job at
a time": a handler that ignores cancellation is detached and the worker moves on (D25). The
indexes are the schema-v3 ones (`activeRun is null` partial predicates).

**Amended (#35, D29):** `ClaimedJob` gains `ClaimDuration` (the coordinator's `LeaseDuration`), which
the worker times its claim by; `ClaimExpiry` stays informational.

## D6 — Lease claiming is its own abstraction with its own store (user directive) — SUPERSEDED by D23

Historical: the lease provider and the `Pug.Scheduling.Leases*` projects were removed in #10; the
lease now lives on the schedule row (D23).

`IExecutionLeaseProvider { TryAcquireAsync( schedule, claimant, expiry ), RenewAsync,
ReleaseAsync, GetAsync }` in Abstractions. Implementation (in-memory, database — same or
different DB — or remote lock service) is transparent to the coordinator; lease state is **never
stored with the schedule** (no lease columns; `ScheduleInfo.ExecutionLease` is composed from the
provider at read time). `Pug.Scheduling.Leases` implements it over its own
`Leases.Data.Abstractions` store (Postgres/SQLite: single-statement conditional upsert
`insert … on conflict(schedule) do update … where expired-or-own`, so exclusivity is the store's
atomicity and any number of coordinators race safely). An InMemory provider was considered and
**rejected as not required**. Leases are deliberately short (default 2 min) and heartbeat-renewed
(worker default 30 s) rather than sized to job timeouts.

## D7 — Third-party handler defensiveness (user directive)

Handlers and their factories (D19) are "third-party" code. `JobOutcome { Successful, Details, Error }` (names
user-specified): handlers report failure by returning unsuccessful **or** throwing — the worker
catches everything, materializes `{ Successful=false, Error }`, treats a null return as
unsuccessful, and never trusts cancellation (lease expiry bounds runaways; an overrunning handler
risks concurrent re-execution). A factory that throws or returns null, or a missing factory, is
likewise an unsuccessful outcome; handler disposal failures are logged and never change it.
`ScheduleRun` embeds `Outcome : JobOutcome` and **keeps** the
worker-classification `Result` string (`RunResults`): TIMED_OUT and SKIPPED runs never reach the
handler, so they have no handler outcome.

**Amended (#10, D25):** "never trusts cancellation" now has a mechanism: a handler that does not
finish within `CancellationGrace` of being cancelled is detached, and the worker moves on. A detached
handler may still be running when its occurrence is retried (or adopted by another worker), so it
may overlap its own retry; handlers must key side effects on `(Schedule, ScheduledFor)`.

## D8 — Task<T> + documented exceptions, not Pug.Lang Result

`Pug.Lang.Result<T>` is a plain value wrapper (no error channel), and `ICorea` — the newest
precedent — uses `Task<T>` with exceptions (`UnknownScheduleException`, `UnknownRunException`,
`NotAuthorized`, `ArgumentException` for validation). Followed the precedent.

## D9 — Retry identity and at-least-once bookkeeping

Side-effect idempotency keys on `(Schedule, ScheduledFor)`: retries re-execute the **original**
occurrence (originally carried via `IDataSession.GetLatestRunAsync`; see the amendment), backoff = `Backoff * 2^(retry-1)` from
now; exhausted retries record terminal failure and advance. A crashed worker's unfinished run is
**adopted** on re-claim (same run row) instead of inserting a duplicate — which keeps the
`(schedule, scheduledFor, attempt)` unique index honest under at-least-once. Reporting for a
deleted schedule surfaces as `UnknownRunException` (delete removes run history; a mid-flight
run's completion is recorded nowhere, per `IScheduler.DeleteAsync` contract).

**Amended (#10, D23):** the retry's occurrence is carried on the schedule row (`occurrence`, non-null
only while `attempt > 0`), so no claim infers it from the latest run row and `GetLatestRunAsync` is
gone. Adoption is decided on the locked row (`OccurrenceState.Classify`: adopt precedes every other
rule), not by matching `(scheduledFor, attempt)` against a run read.

**Amended (#45):** a claim hands out the run as stored, not as composed. `StartRunAsync` reads the run
back after inserting it, as `AdoptRunAsync` does, so the first claim and any adoption hand out the
same `ScheduledFor`. A manual run's occurrence is the clock's now, and a store may keep it at a coarser
precision (Postgres: microseconds) than a host clock produces (100 ns ticks).

**Amended (#53, D30):** adoption is gone. A crashed worker's occurrence is put back to PENDING by the
next claim that reaches it after its lease lapsed, and claimed again as a **new run** with the next
attempt; the interrupted run is finished `ABORTED`. A restarted holder re-takes its occurrence the
same way. The retry identity is the occurrence row (`OccurrenceInfo`), not columns of the schedule
row. `(schedule, scheduledFor, attempt)` stays unique among the runs that were not `ABORTED`.

## D10 — MANUAL trigger is first-class (user directive)

`ScheduleState.RunRequested` (+ `runRequested` column): raised by run-now via `RequestRunAsync`,
consumed **transactionally by the claim that honors it** (`ClearRunRequestAsync` with the run
insert), defensively cleared by `UpdateNextRunAsync` and `RecordOccurrenceCompletionAsync`.
Trigger precedence at claim: MANUAL > RETRY > MISFIRE > SCHEDULE. A manual request during retry
backoff accelerates the pending attempt but keeps the original occurrence. A run-now raised while
the same schedule is mid-execution is treated as satisfied by that execution (completion clears
the marker) — deliberate.

**Amended (#10, user directive change; D23):** the last sentence is withdrawn. It let a run-now move
`nextRun` while a run was active, so the occurrence was duplicated after a crash.
- **Run-now is refused while a run is active, live or lapsed** (awaiting adoption):
  `RunInProgressException { Schedule, Run, Holder, LeaseExpiry }`, 409 over HTTP with a
  `RunInProgressResultInfo` body (`Pug.Scheduling.WebApi.Models`); the client rebuilds the exception.
- **The marker never moves `nextRun`.** `RequestRunAsync`, `ClearRunRequestAsync` and the defensive
  clearing are gone; the claim that honors the request clears it in its own unit.
- **Manual runs are not retried**: a failed manual run leaves the occurrence grid alone.
- **A manual run during retry backoff accelerates the retry**: it carries the retry's attempt and
  occurrence and counts as that retry.
- **RUN_ALL keeps its backlog** across a manual run; **FIRE_ONCE and SKIP coalesce** an occurrence
  already due when the run started (rules in `CompletionRules`).

**Amended (#53, D30, user decision):** the `RunRequested` marker is gone. Run-now creates a `MANUAL`
occurrence, scheduled for and due at now. It is **accepted while a run is in progress** (the manual
occurrence waits: one run of a schedule at a time; amended by D32, the instance limit), and refused with `RunNowRefusedException`
(`RunNowRefusals`: `PAUSED`, `MANUAL_PENDING` while an earlier manual occurrence is PENDING,
`DISABLED` reserved; 409 `RunNowRefusedResultInfo`). A manual occurrence is retried like any other,
has no claim priority (due-time order), never accelerates a pending retry, and its conclusion
creates no next occurrence, so FIRE_ONCE/SKIP no longer coalesce into it. The amendment above
(refused while a run is active, not retried, accelerates a retry, coalescing) is history.

**Amended (#53 stage 2, D31):** run-now is also refused while the schedule is disabled (`DISABLED`),
and a deleted schedule refuses it with `ScheduleDeletedException` (409, reason `DELETED`). A
MANUAL occurrence held by a pause (PAUSED) still counts as pending for `MANUAL_PENDING`.

## D11 — Misfire policies

Occurrence is misfired when overdue beyond `MisfirePolicy.Threshold` (default 5 min).
`FIRE_ONCE` (default): coalesce — execute once (trigger MISFIRE), next occurrence is the first grid
slot after now (`Next( r, T, now )`, phase kept). `SKIP`: record a SKIPPED run (audit trail), advance, release — no execution. `RUN_ALL`:
execute, and completion steps one slot from the *executed* occurrence (`Next( r, T, T )`), naturally
catching up one by one.

**Verified/amended (#10, sub-phase C):** the baselines are applied by `CompletionRules.NextOccurrence`
on completion and on a SKIP, and an interval's grid keeps its phase (D12), so FIRE_ONCE/SKIP coalesce
onto the original grid rather than drifting from "now". A manual run does not advance RUN_ALL's
backlog (D10).

**Amended (#53, D30):** misfire classification applies only to a PENDING occurrence that was never
claimed and is not MANUAL. A SKIP occurrence becomes `SKIPPED` (with a SKIPPED run record, attempt 0)
and the next occurrence is created; under FIRE_ONCE a late occurrence is skipped when a later late
one exists, and the latest runs as `MISFIRE`; RUN_ALL's conclusion creates the occurrence after the
chain's latest one, possibly in the past, so a backlog is worked through one occurrence at a time.
An occurrence claimed before (it has a last run) is never classified, even after a release gave its
attempt back.

## D12 — Time and storage conventions

Cronos for cron math, evaluated in the recurrence's IANA `TimeZone` (DST: skipped times jump
forward); interval mode is UTC arithmetic from the previous occurrence; `NotBefore`/`NotAfter`
clamp/exhaust (amended in #10, below). Everything persisted/compared in UTC. Durations stored as whole-second bigint
columns (no TimeSpan handlers); SQLite DateTimes as invariant ISO-8601 TEXT (chronologically
comparable); `ActionContext`/`RunSummary`/`JobOutcome` as JSON text columns via
`JsonTypeHandler<T>`. Run trigger column is `runTrigger` (`trigger` is reserved in Postgres).
Deletes are explicit (runs then schedule) rather than relying on FK cascade enforcement.

**Amended (#10, sub-phase C):** `RecurrenceCalculator` exposes `GetFirstOccurrence( r, now )` and
`GetNextOccurrence( r, previous, after )`. Cron: the next occurrence strictly after `after`.
Interval: `previous + k·I` for the smallest `k >= 1` landing after `after`, so the grid keeps its
phase instead of drifting. First occurrence of an interval: with `NotBefore` set, the smallest `NotBefore + k·I`
(`k >= 0`) at or after `now` (`NotBefore` anchors the grid); without it, `now + I` (previously
`NotBefore + I`). `NotBefore`/`NotAfter` clamp
every result. Registration and a recurrence change use `GetFirstOccurrence`, but a definition update
changes `nextRun` only when the schedule is idle (`attempt = 0`, no run active) and the recurrence
changed; during a run it leaves `nextRun` alone and the completion applies the new recurrence
(`DefinitionRules.NextRunAfterUpdate`).

**Amended (#33):** every schedule duration (`Interval`, `Threshold`, `Backoff`, `Timeout`) must be
whole seconds, because the stores keep whole-second columns and truncated a fraction silently (a
sub-second interval became zero and divided by zero at completion). `Scheduler` and
`RecurrenceCalculator.Validate` reject a fraction with `ArgumentException` (400), through one shared
rule (`DurationRules`). Minimums: interval and timeout at least 1 s (a zero timeout still means
"omitted", replaced by `DefaultTimeout`, so a stored timeout is never zero), backoff not negative.
`SchedulerOptions.MinimumMisfireThreshold` (default 15 s) is a floor on every `MisfirePolicy.Threshold`
and on the default; a smaller one would turn every claim into a misfire. The `Scheduler` constructor
validates the options (whole seconds, defaults within their minimums). `RecurrenceCalculator` throws
`InvalidOperationException` for a non-positive interval read from a row written before validation.

**Amended (#41):** a specified `Timeout` must be at least **5 s** (`DurationRules.MinimumTimeout`),
and so must `SchedulerOptions.DefaultTimeout`; zero still means "omitted". A shorter timeout leaves a
handler too little time once worker overheads (handler creation, claim round trips, cancellation)
are counted. The floor is fixed, not host-configurable. It applies when a definition is registered or
updated; stored schedules are not rewritten.

**Amended (#47):** `Recurrence.TimeZone` must be an IANA identifier; `RecurrenceCalculator.Validate`
refuses a zone whose `TimeZoneInfo` is not IANA (`HasIanaId`), so a Windows ID is a 400 at
registration and update. The zone is resolved again at every completion, on the coordinator's host,
and IANA IDs are what every platform's tz database knows natively; a Windows ID resolves on Linux only
through ICU's conversion. Hosts need ICU and an up-to-date tz database (Linux: `libicu`, `tzdata`, no
`InvariantGlobalization`); one that cannot resolve a schedule's zone fails every completion of it.
This closes the last validated-data path of #43's failing-completion loop.

**Amended (#53, D30):** the occurrence's trigger column is `occurrenceTrigger` (`trigger` is reserved),
like `runTrigger`. A definition update replaces future occurrences (scheduled after now) with the
new recurrence's first only when the recurrence changed, and keeps due, running and retrying ones;
the "only when idle" rule above is history.

## D13 — Job types: schedulable vs executable

`IJobTypeRegistry` (Abstractions) separates what is *schedulable* at the API host from what is
*executable* where (handlers may live in other processes). Scheduler DI
(`Pug.Scheduling.DependencyInjection`): `AddJobPayloadValidator<T>(jobType)` (keyed singleton) and
`AddSchedulableJobType(jobType)`, both of which mark the type schedulable. Worker DI
(`Pug.Scheduling.Worker.DependencyInjection`, D19): `AddScheduledJobHandler<T>(jobType)` and
`AddScheduledJobHandlerFactory<T>(jobType)`, which register how a type is *executed* and no longer
mark it schedulable — an in-process host calls `AddSchedulableJobType` as well. Unregistered job
types are rejected at registration.

## D14 — Dispatch transport (SUPERSEDED by D19)

`IScheduledJobDispatcher` is the long-lived transport strategy (one per worker host, not per
job): in-process v1 (no broker exists in the ecosystem; DB lease already gives at-least-once).
Future webhook shape: standalone scheduler host (WebApi + worker) with a `WebhookJobDispatcher`
POSTing `ScheduledJobContext` to per-job-type endpoints — needs service-to-service auth +
owner-identity conveyance + a completion protocol; deliberately deferred.

## D19 — No dispatch layer; handler factory registry (execution rework, sub-phase B)

Supersedes D14. There is no `IScheduledJobDispatcher`: running a job somewhere else (e.g. calling a
webhook) is the **handler's** responsibility, so a webhook is just a handler whose `ExecuteAsync`
makes the call. This leaves one extension point instead of two.

- **Factory registry keyed by job type.** `IScheduledJobHandlerFactoryRegistry.GetFactory( jobType )`
  returns the `IScheduledJobHandlerFactory` for the type, or null (worker reports `FAILED`, "No
  handler registered for job type"; retried per policy).
- **The factory takes the context.** `Create( ScheduledJobContext )` lets a factory pick or configure
  a handler per run (tenant, owner, payload).
- **The handler receives the timeout.** `ExecuteAsync( context, timeout, cancellationToken )` —
  the schedule's execution timeout, which the worker still enforces; handlers calling elsewhere can
  pass it on.
- **The worker disposes handlers** after every run (`IAsyncDisposable`, else `IDisposable`),
  whatever the outcome; dispose failures are logged and swallowed.
- **Two new projects.** `Pug.Scheduling.JobHandler.Abstractions` (multi-target, depends on Models
  only: all a handler author needs) and `Pug.Scheduling.Worker.DependencyInjection` (net10.0;
  `AddSchedulingWorker` — `AddSchedulingWorkers` since D20 — `AddScheduledJobHandler<T>`,
  `AddScheduledJobHandlerFactory<T>`). The
  worker host's DI is separate from the scheduler's because an out-of-process worker host must not
  reference `Pug.Scheduling`, the data stores or the lease stores. `AddScheduledJobHandler<T>` keeps
  one DI scope per run: its factory creates the scope and the returned handler wrapper disposes it.
- **Behaviour change:** handler registration no longer marks a job type schedulable; that bookkeeping
  stays in `Pug.Scheduling.DependencyInjection` (`AddSchedulableJobType`, `AddJobPayloadValidator`).
- Worker logging was completed (started/stopping, paused/resumed, claimed, finished, timed out,
  failures, dispose failures; Debug for empty polls and renewals).

## D15 — WebApi surfaces

Three separately mapped surfaces, each carrying **its own route prefix** rather than relying on
the host to supply one: a host's routes cannot be assumed to be the scheduler's alone, and the
scheduler host serves more than one scheduling surface at once (user directive). **Amended (D28):** the
segment is the default of a host-configurable base path, and each surface takes authorization policies.

| Extension | Package | Routes |
|---|---|---|
| `MapSchedulingEndpoints()` | `Pug.Scheduling.WebApi` | `GET/POST schedules`, `GET/PUT/DELETE schedules/{identifier}`, `POST schedules/{identifier}/pause|resume|run`, `GET schedules/{identifier}/runs` |
| `MapExecutionCoordinatorEndpoints()` | `Pug.Scheduling.WebApi` | `POST executionCoordinator/JobRunClaims`, `POST executionCoordinator/JobRuns/{run}/leaseRenewal?claimant=&worker=`, `POST executionCoordinator/JobRuns/{run}/abandonment?claimant=&worker=` (D27), `POST executionCoordinator/JobRuns/{run}/completion?claimant=&worker=` |
| `MapSchedulerWorkerEndpoints()` | `Pug.Scheduling.Worker.WebApi` | `GET workers`, `GET workers/{worker}`, `POST workers/{worker}/pause|resume` (D20) |

- **Coordinator endpoints are the out-of-process worker's transport** (user directive): the wire
  contract is `IExecutionCoordinator` unchanged, so D5 holds over HTTP — a remote worker still
  never reaches the data backend, and due-ness/misfire/retry/next-occurrence stay behind the
  facade. Request bodies `JobRunClaimRequest { Claimant, Worker, JobType }` (`JobType` optional) and
  `JobRunCompletion { Result, Outcome }` live in **`Pug.Scheduling.WebApi.Models`** (see D17): HTTP
  surface contracts, not domain models — nothing but the transport uses them — and deliberately
  outside the ASP.NET-referencing WebApi packages so a worker host's client never pulls those in. A claim answers `200` with
  the `ClaimedJob`, or `204` when nothing is due (the client maps it back to null). Renewal answers
  `200` with the coordinator's boolean: a lost claim is an expected heartbeat outcome, not a request
  failure. Renewal and completion identify the caller by query `claimant` and `worker`; the worker
  number is parsed by the handler, so an omitted or malformed one is a structured 400 like any
  other.
- **Worker management endpoints are their own package** `Pug.Scheduling.Worker.WebApi` (user
  directive): a worker hosted out-of-process reaches the scheduler solely through the coordinator
  transport and must not have to reference packages it does not need. They manage the workers
  hosted in the serving process through `ISchedulerWorkerRegistry`, addressing each by its
  host-wide worker number (D20): `GET workers` lists only the workers whose claimant the caller
  holds `GetInfo` for (200 with an empty array when none — the caller may be entitled to workers
  another host runs); `GET workers/{worker}` returns one `WorkerInfo`; `POST
  workers/{worker}/pause|resume` return the resulting `WorkerInfo`. An unknown number is 404 and a
  missing grant on that worker's claimant 403. The number comes before the grant check because the
  claimant the grant is qualified by is the worker's, so an authenticated caller can learn which
  numbers exist, nothing more.
- **Authorization stays with the facades** (see D16). Schedule and coordinator endpoints perform
  none of their own; they require an authenticated caller with a principal (D28, #34) and map outcomes: `NotAuthorized` → 403,
  `UnknownScheduleException`/`UnknownRunException` → 404, `ClaimNotHeldException` → 409 (completion
  only), `RunInProgressException` → 409 with a `RunInProgressResultInfo` body (run route only;
  amended in #10), `ArgumentException` → 400 `BadRequestResultInfo`. This mapping lives once, in `FacadeResults.TranslateAsync`, which wraps every
  facade call, so no route can miss one. Worker management endpoints remain the one exception —
  `ISchedulerWorker` is a local control surface with no facade behind it — so they check
  `WorkerSecurityOperations` on `SecurityObjectTypes.SchedulerWorker`, qualified by claimant, with
  no owner exemption.
- **`ISchedulerWorker` moved to Abstractions and `WorkerInfo` to Models** (from
  `Pug.Scheduling.Worker`): both WebApi packages multi-target `net6.0;net8.0;net10.0` and cannot
  reference the net10.0-only worker implementation. `ISchedulerWorkerRegistry` sits beside it for
  the same reason (D20). The interface stays synchronous — it manages
  the locally hosted instance, not a remote one.
- **Owner is conveyed as an `ownerType`/`ownerIdentifier` query pair** (Groups' `Subject`
  convention) rather than a new request contract; supplying one half without the other is a 400.
- **Run-now answers 202, not 200**: the request only raises a marker for a worker to claim. **Amended
  (#10):** it answers 409 `RunInProgressResultInfo` while a run is active (D10), and 400 for a
  definition whose `Timeout` exceeds `TimerBounds.Maximum` at registration/update (D25).
- Query parameters the handler validates are declared nullable so omission reaches the handler
  and yields a structured `BadRequestResultInfo`, instead of model binding failing with an empty
  400 body.

## D16 — The execution coordinator authorizes its own callers (user correction)

Authorization for `IExecutionCoordinator` lives **inside `ExecutionCoordinator`**, not in the
coordinator endpoints where it was first placed. Keeping it in the facade holds every transport
to the same grants — the HTTP layer would only have guarded the one transport it happens to serve.
(Every transport that presents a principal, that is: see the amendment below on calls without one.) Each operation requires its `CoordinatorSecurityOperations` grant
on `SecurityObjectTypes.ExecutionCoordinator` qualified by the **claimant identity being acted
as** (`ResourceQualifiers.ExecutionCoordinator`), so one worker's credentials cannot claim, renew,
or complete runs as another. There is no owner rule: execution is an operator concern, not the
schedule owner's.

**Claimant is the group identity; the lease holder is the worker** (rework sub-phase A). Every
coordinator call carries `claimant` and `worker` (a number, 1 or greater). Grants are qualified by
the claimant alone, so every worker of a group shares them; the lease is held as
`"{claimant}/{worker}"`, composed inside `ExecutionCoordinator` and handed to
`IExecutionLeaseProvider` unchanged, so two workers of one group never share a claim. `/` is
therefore reserved: a claimant containing one, or a worker below 1, is an `ArgumentException`
(400 over HTTP). A restarted worker presenting the same claimant and number is the same holder: the
lease store lets a holder re-take its own live lease, and the coordinator adopts the unfinished run
(D9) rather than recording a duplicate — restart takeover needs no lease-provider change. The
corollary is that worker numbers must be unique within a claimant across live processes.

`ExecutionCoordinator` logs its transitions through `ILogger<ExecutionCoordinator>` with structured
`{Claimant}`, `{Worker}`, `{Schedule}`, `{Run}`, `{ScheduledFor}`, `{Attempt}`: claims, adoptions,
completions, retries and misfire skips at Information; lost lease races, no due work and computed
next occurrences at Debug; authorization denials, renewals from a worker that no longer holds the
claim, refused or lapsed-claim completions, and stale due candidates at Warning; a failure
preparing a claimed job at Error, before its lease is released and the error rethrown.

**A completion is accepted only if the reporter can be verified to hold the run.** *(Superseded in
#10 by D23: the authority is the schedule row's `holder`; `ScheduleRun.ClaimedBy` is audit only.
The rules below are history.)* The run records
its holder (`ScheduleRun.ClaimedBy`, `"{claimant}/{worker}"`), set when the run is inserted
(including a misfire-SKIP run) and transferred when a later claim adopts the unfinished run (D9).
`ReportCompletionAsync` then: refuses a run that is already finished (a duplicate report must not
re-complete it or advance the schedule again); accepts a report from the recorded holder even if
its lease has lapsed, since the run is still recorded as its own (logged as a warning); refuses a
report from anyone else; and, for a legacy row with no recorded holder, accepts only if the
current lease holder is the reporter. Every refusal logs a warning and throws
`ClaimNotHeldException` before any write (409 over HTTP, mapped back by the client). The
completing update repeats the check in the same statement (`where finished is null and claimedBy =
holder`), so an adoption that lands between the checks and the write still refuses the completion
instead of overwriting the adopter's run. `SchedulerWorker` already logs and swallows a failed
completion report.

**A call arriving with no principal at all is trusted and skips the check** (user directive).
Every endpoint in front of the coordinator requires an authenticated caller before dispatch, so a
call that crossed a transport always carries a principal; the absence of one identifies an
in-process caller. An in-process `SchedulerWorker` therefore needs no service identity and holds
no grants — its `BackgroundService` polls simply run outside any authenticated request. Hosts
should note the corollary: an `ISecurityManager` that manufactures a non-null anonymous or system
principal for background contexts will be *checked*, not skipped, and must then be granted.

**Amended (#34): the trust is kept, for in-process calls only.** Since D28 a host's policies had
replaced the default policy, so a permissive policy or `DefaultPolicy`, `.AllowAnonymous()` on the
returned group, or an `ISecurityManager` mapping an authenticated caller to no principal let a
remote call reach the coordinator without one and skip every grant. Under no supported
configuration does a call through the `Map…Endpoints` now reach a facade without a principal: an
endpoint filter on every API group — which runs whatever the policies admit, and even under
`.AllowAnonymous()` — refuses an unauthenticated caller (challenge, 401) and an authenticated one
the host's `ISecurityManager` maps to no principal (403: the credentials are valid, so
authenticating again cannot help). Named host policies are also added to an always-required
authenticated user (D28). The filter makes no grant decision.

**Warning — other transports.** The coordinator cannot tell a call that crossed a transport from
an in-process one; it sees only whether there is a principal. Any transport a host binds the
coordinator to other than `MapExecutionCoordinatorEndpoints` — its own controller, a gRPC service, a
message consumer — must establish the caller's principal before calling it, or every coordinator
grant is skipped for its callers. The warning is repeated on `IExecutionCoordinator`.

**Amended (#35, D29):** a refused (`NotAuthorized`) renewal or completion is retried within the lease,
then the claim is lost or the outcome dropped (a dropped success is remembered and replayed); a
refused claim slows the worker's polling. The worker never pauses itself. "`SchedulerWorker` already logs and
swallows a failed completion report" above is history.
(`Scheduler` is unaffected and still requires a principal — it derives schedule `Owner` and audit
contexts from it.)

**Amended (#54, D33):** the grants are qualified by the domain as well as by the claimant:
`{ Domain, Type = EXECUTION_COORDINATOR, Identifier = claimant }`
(`ResourceQualifiers.ExecutionCoordinator( claimant, domain )`). The domain is a dedicated claim's
domain, each domain a shared claim tries, or the run's domain for a renewal, release or report, read
in a read unit before the transition's write unit. "Grants are qualified by the claimant alone" above
is history.

## D17 — API clients

`Pug.Scheduling.Client` implements **both** facades over the 1e routes: `SchedulerClient`
(`IScheduler`) and `ExecutionCoordinatorClient` (`IExecutionCoordinator`), the latter being what an
out-of-process worker host binds so `SchedulerWorker` runs unchanged against a remote scheduler
(user directive). Built on `Pug.HttpApiClient` 0.6.0; the package references only Abstractions, so
a worker host pulls in no ASP.NET-referencing package. **Amended (D35):** `ExecutionCoordinatorClient` now has a package of
its own, `Pug.Scheduling.ExecutionCoordinator.Client`, so a worker host also pulls in none of the
scheduler's contracts.

- **Substitutability is the contract.** The clients reproduce the facades' documented exceptions,
  reversing the endpoints' mapping: 403 → `NotAuthorized`, 404 → `UnknownScheduleException` /
  `UnknownRunException`, 400 → `ArgumentException` rebuilt from the `BadRequestResultInfo` body.
  401 stays the transport's `AuthenticationException`: no facade contract covers failing to
  authenticate.
- **`Pug.Scheduling.WebApi.Models` holds every HTTP surface contract** (user directive):
  `BadRequestResultInfo`, `JobRunClaimRequest`, `JobRunCompletion`. Both the `.WebApi` projects that
  render them and the `.Client` projects that read them back may reference it. It sits apart from
  the domain models — these describe the transport, and nothing in the domain uses them — and apart
  from the ASP.NET-referencing WebApi packages, since a worker host must not pull those in. It
  references Models only for the domain types the contracts carry (`JobOutcome`).
- **Renewal returns `false`, not an exception**, so a worker can tell "no longer mine" from "the
  call did not get through".
- No worker-management client: `ISchedulerWorker` is synchronous and documented as local control
  of the in-process instance; a remote one would need a different, async contract.
- No DI extensions in the client package — binding is one registration, and keeping
  `Microsoft.Extensions.DependencyInjection` out keeps the package usable from a bare worker host.
  The README carries the wiring.
- Workaround: `Pug.HttpApiClient` 0.6.0 aggregates the query collection without a seed, so an
  **empty** (non-null) query dictionary throws where null is handled. The client passes null when
  it has nothing to ask.

## D18 — SQLite timestamps are stamped UTC on read (defect found in 1f)

The SQLite stores keep timestamps as ISO-8601 text without an offset, so the provider returned them
as `DateTimeKind.Unspecified` while the Postgres `timestamptz` columns return `Utc` — the two
providers disagreed, and a consumer calling `ToLocalTime()` on a schedule's `NextRun` would have
shifted a value that was already UTC. Both SQLite sessions now stamp `DateTimeKind.Utc` on read
(schedule `NotBefore`/`NotAfter`/`NextRun`, run `ScheduledFor`/`Started`/`Finished`, lease
`Expiry`). JSON columns were never affected — `System.Text.Json` round-trips the `Z`.

Surfaced by the client round-trip tests, which assert on `Kind` because the wire format makes the
difference visible; the in-process tests had only ever compared instants.

## D20 — Worker groups, host-wide numbering, per-worker management (execution rework, sub-phase C)

A worker host runs one or more **worker groups**. `AddSchedulingWorkers( WorkerOptions options =
null, Func<IServiceProvider, IExecutionCoordinator> coordinator = null )` replaces
`AddSchedulingWorker` and is called once per group. A group is `WorkerOptions.Workers` (default 1)
identical `SchedulerWorker`s sharing a `Claimant` and an optional `JobType` filter (null claims any
type); each worker claims, executes and reports one *attended* job at a time (amended in #10: D25
adds detached handlers, `WorkerInfo.DetachedJobs`, and the `CancellationGrace` and
`MaxDetachedHandlers` options).

- **Numbers are host-wide and deterministic**: 1..N across every group, in registration order,
  assigned at registration by an accumulator kept as a singleton instance in the service
  collection (the `JobTypeRegistrations` pattern). Unique-per-host numbers keep holders distinct
  even when two groups share a claimant; deterministic ones make a restarted host present the same
  holders again. A worker is constructed with its number; it claims with `ClaimDueJobAsync(
  claimant, number, JobType )` and renews and reports with the same number.
- **The default claimant is `Environment.MachineName`**, stable across restarts (the random suffix
  is gone). **Restart takeover** follows from D16: a restarted worker presenting the same claimant
  and number is the same lease holder (`claimant/number`), re-takes its own live lease and adopts
  its unfinished run instead of waiting out the lease. (#10, D23: the due pre-filter and
  `OccurrenceState.Classify` match `holder = @holder` on the schedule row.) The corollary: **two worker processes on one
  machine must set distinct claimants**, or their identically numbered workers would take each
  other's claims as their own.
- **Validation** (`WorkerOptions.Validate()`, run at registration and by the worker): claimant not
  blank and free of `/`; `Workers >= 1`; `JobType` null or not blank (#10 adds positive intervals,
  `CancellationGrace >= 0`, durations within `TimerBounds.Maximum` and `MaxDetachedHandlers >= 1`). The worker additionally
  requires a number of 1 or more. An invalid group fails at `AddSchedulingWorkers` and consumes no
  numbers.
- **Per-group coordinator credentials.** The optional `coordinator` factory supplies the group's
  `IExecutionCoordinator` — typically an `ExecutionCoordinatorClient` whose `HttpApiClient` carries
  the group's own credentials decorator, matching grants qualified by that group's claimant (D16).
  It is invoked once per group and the result shared by the group's workers; without it the group
  resolves `IExecutionCoordinator` from the container.
- **Per-worker management.** `ISchedulerWorker` stays per instance; the single `ISchedulerWorker`
  registration is replaced by `ISchedulerWorkerRegistry { Workers; Find( worker ) }` in
  Abstractions (implemented by `SchedulerWorkerRegistry` in `Pug.Scheduling.Worker`), so the
  multi-targeted endpoints can see it. `WorkerInfo` gains `Worker` and `JobType`. Routes and
  authorization: D15. Grants remain `SCHEDULER_WORKER` qualified by the worker's claimant, so a
  group's workers share them.
- **Graceful shutdown releases the claim** when the handler has stopped (D27); the worker's
  `AbandonTimeout` (default 5 s) bounds that call.
- **Each worker is its own `IHostedService` singleton**, registered as `AddSingleton<IHostedService>(
  provider => registry.Find( number ) )` — the same instance the registry hands to management.
  **Not `AddHostedService( factory )`**: it uses `TryAddEnumerable`, which deduplicates factory
  registrations by implementation type, so every `SchedulerWorker` after the first would be dropped
  silently. Tests assert N distinct hosted services and N workers polling; swapping
  `AddHostedService` back in fails them.
- Worker log lines that describe the worker (started, stopping, paused, resumed, claim failure,
  no due work) carry `{Claimant}/{Worker}` and the group's `{JobType}` (`any` when unfiltered); job
  lines keep the job's `{JobType}`.
- **Amended (#35, D29):** `WorkerInfo.Fault` (`WorkerFaults.ClaimRefused`) says the coordinator is
  currently refusing the worker's claims; it does not imply `Paused` and clears when a claim is
  answered. `WorkerOptions.RefusedPollRetryInterval` (default 1 min) paces a refused worker's polls.
  Restart takeover is unchanged; it is the reason the worker must not poll while it still holds a
  claim.

**Amended (#53, D30):** restart takeover re-takes the holder's IN_PROGRESS occurrence as a new run (the
interrupted one `ABORTED`), using an attempt; the holder may re-take once at `MaximumAttempts`.

## D21 — Lease arbitration runs READ COMMITTED (defect found by the Postgres tests) — SUPERSEDED by D23

Historical: the lease provider is gone (D23). The READ COMMITTED finding survives as `UnitsOfWork.Write` (D24).

`Pug.Application.Data`'s `ExecuteAsync`/`PerformAsync` open a default `TransactionScope`, whose
isolation is **Serializable**, and Npgsql enlists at `SERIALIZABLE`. There the losing side of a
lease race does not see its conditional upsert affect no rows: Postgres fails it with `40001:
could not serialize access due to concurrent update`, so a coordinator that lost a claim race threw
instead of moving to the next candidate. SQLite serializes writers and never showed it.
`DatabaseExecutionLeaseProvider` now runs every operation in its own (`RequiresNew`) READ COMMITTED
transaction — the semantics the single-statement arbitration (D6) was written for — and lease
state is never committed as part of a caller's transaction.

The schedule store followed in D22.

## D22 — The schedule store runs READ COMMITTED; adoption is conditional (#5) — PARTLY SUPERSEDED by D24

Historical, with these parts no longer true after #10: "SQLite units are not atomic" (D24: they are,
through self-enlistment); the finished-occurrence guard and the conditional adoption
(`ClaimRunAsync`) were replaced by locking the row and deciding on it (D23); the single-statement
conditions and the "`UpdateDefinition` vs. completion" lost update are gone for the same reason
(#8, F3). What stands: units run in their own `RequiresNew` READ COMMITTED transactions
(`UnitsOfWork.Write`).

**Every schedule-store unit of `ExecutionCoordinator` and `Scheduler` runs in its own
(`RequiresNew`) READ COMMITTED transaction**, the D21 pattern. This was checked unit by unit: none
acts on a read made in the same transaction. The coordinator's reads (due candidates, latest run,
run, schedule) and the `Scheduler`'s read of the existing schedule are units of their own. The
multi-statement units only write: insert run + clear request, skip run + record occurrence,
complete run + record occurrence, and the `Scheduler`'s two deletes. Races between writers are
settled by single-statement conditions (`CompleteRunAsync`, now `ClaimRunAsync`) and by the
execution lease. Serializable therefore protected nothing. On Postgres it made the loser of a race
on one row fail with `40001` instead of having its conditional write affect no rows, or instead of
applying its write once the other committed. The race tests reproduce this when either facade is
put back to Serializable:
- a late completion racing an adoption: `40001` on either side;
- `Pause`/`RunNow`/`UpdateDefinition` racing a completion: `40001` on the management side, or a
  completion rolled back. A rolled-back completion leaves its run unfinished, to be adopted and
  executed again.

**Adoption is conditional.** `IDataSession.ClaimRunAsync` returns `bool` and updates only `where
identifier = @run and finished is null`. A late completion by the previous holder can land between
the claim's latest-run read and its adoption. When it does, the claim adopts nothing: it logs a
warning, releases the lease, leaves any run request alone, and moves to the next candidate. The
unconditional transfer handed the adopter an already-finished run to execute again.

**A claim never re-records a finished occurrence.** The due candidate is read before the lease is
taken, and the "advanced since the due read" check used that same stale read, so it could not fire.
A completion that landed between the due read and the latest-run read left the claim inserting the
same `(schedule, scheduledFor, attempt)` again. That fails on `uxScheduleRunFire`, a raw exception
out of `ClaimDueJobAsync`. Both providers showed it. When the latest run is finished and is
exactly the occurrence and attempt about to be recorded, the candidate is now discarded as stale,
the same way. The decision rests on the finished run itself, not on the schedule's advance:
**SQLite units are not atomic.** Microsoft.Data.Sqlite connections do not enlist in the
`TransactionScope`, so each statement commits on its own (a probe confirmed it: a write followed
by an exception is not rolled back, under either scope). A completion's finished run can therefore
be visible on SQLite before its schedule advance. On SQLite the isolation options are a no-op.

Trade-offs of leaving Serializable:
- **Pause / resume vs. completion:** different columns; both apply. No loss.
- **`RunNow` vs. completion:** last writer wins on `nextRun`/`runRequested`. A request recorded
  before the completion is cleared by it, as it always was for a request raised while a run is
  executing.
- **`UpdateDefinition` vs. completion: a lost update that predates D22.** With an unchanged
  recurrence, the update writes back the `nextRun` it read before the completion. If the
  completion commits in between, the schedule's `nextRun` reverts to the occurrence just executed.
  Nothing executes twice: every claim finds that occurrence and attempt already finished and
  discards the candidate (before D22 it failed on `uxScheduleRunFire` instead). But the schedule
  stalls until a later definition update or run request moves `nextRun`. When the recurrence
  changes, the completion's `nextRun`, computed from the old recurrence, can win once instead.
  Both reads sit in units separate from their writes, so Serializable never covered them; it only
  turned the in-flight subcase into `40001`. A variant of the race test that asserts the advance
  showed the lost update at Serializable as well as at READ COMMITTED, on both providers. Not
  fixed here. The fix is to write `nextRun` only when the recurrence changes, or only if it still
  holds the value read.
- **Ambient transactions:** like the lease provider, the facades no longer enlist in a caller's
  `TransactionScope`. A host that wrapped `RegisterAsync` in a transaction of its own no longer has
  the registration enlisted in it (Postgres; SQLite never enlisted).

**Amended (#54, D33):** a group may name a `WorkerOptions.Domain`, which makes it a dedicated group
(its claims take that domain's work only); without one it is a shared group, offered the domains in
turn. `WorkerInfo` gains `Domain`, and the worker's log lines name the domain, or `shared`. Restart
takeover still holds: a shared claim tries the domains where its worker holds a running occurrence
first, and a dedicated group's worker re-takes its own occurrence in its domain. A worker moved from
one domain to another under the same claimant and number no longer reaches the occurrence it held
in the old domain; that occurrence lapses and is put back.

## D23 — Execution state on the schedule row; every transition is lock, decide, write (#10; supersedes D6 and D21)

The coordinator's bugs (#7, #8, #9, F1, F3, the PR #6 patches) shared two causes. A running schedule
looked like an occurrence that had not started, so every claim inferred its state from the latest run
row and a separate lease. And no deciding read shared a transaction with its write. The redesign
(user decision, 2026-11-14) fixes both.

- **Schema v3 (nullable columns, v2 script names unchanged):** `activeRun`, `holder`
  (`claimant/worker`), `leaseExpiry` (unindexed, so heartbeats stay HOT updates on Postgres) and
  `occurrence` (the retry identity, non-null only while `attempt > 0`). The due indexes are recreated
  as partial indexes on `activeRun is null`, plus `ixScheduleRequested` and `ixScheduleActive`. The
  upgrade backfills `occurrence` from the latest run with `attempt > 0`, and turns each unfinished v2
  run into `activeRun`, with `holder` from its `claimedBy` and `leaseExpiry` at the epoch: lapsed, so
  the next claim adopts it.
- **Every transition is one write unit** (`UnitsOfWork.Write`): lock the schedule row, decide in C#
  on what was locked, write by identifier, commit. Claim, adopt, skip, renew and complete are
  transitions of `ExecutionCoordinator`; run-now, definition update and delete are `Scheduler`'s. The
  lock replaces every policy-bearing SQL condition (the guard, conditional adoption, the stale
  check).
- **Rules are small internal pure functions in `Pug.Scheduling`**, unit-tested without a database:
  `OccurrenceState.Classify` (adopt > MANUAL > RETRY > MISFIRE/SKIP/SCHEDULE),
  `CompletionRules` (retry, manual-run rules, baselines) and `DefinitionRules` (when `nextRun` may
  change). **`IDataSession` holds storage primitives only**: reads (`GetScheduleAsync`/
  `GetScheduleByActiveRunAsync( …, RowLock )`, `GetDueCandidatesAsync`, runs) and unconditional
  writes by identifier (`SetExecutionAsync`, `SetOccurrenceStateAsync`, …). No session method
  encodes a rule. The due query is the one place where SQL mirrors policy: a coarse pre-filter for
  index use, documented as mirroring `Classify`, returning a superset; the decision is re-made on
  the locked row.
- **The holder on the schedule row is the authority** for renewal and completion; a completion by a
  holder whose lease lapsed but was not adopted is accepted with a warning. `scheduleRun.claimedBy`
  is audit only. A schedule with a lease always has a run in progress.
- **Leases projects removed:** the four `Pug.Scheduling.Leases*` projects and
  `IExecutionLeaseProvider` are deleted; `ScheduleInfo.ExecutionLease` is composed from the row.
- **D20 restart takeover is by holder:** a claim whose holder equals the row's holder adopts the
  unfinished run even while the lease is live.
- **Delete locks the row first**, then removes runs and the schedule in one unit; a worker mid-run
  fails its next renewal and its completion gets `UnknownRunException` (unchanged behaviour).
- **Failing candidates are isolated:** a candidate that fails is logged at Error and the claim moves
  on (#7), but when every candidate failed (none claimed, none handled as "no longer qualifies"
  or passed over), the claim rethrows the last failure rather than reporting an idle window.
- **Claim lock mode (amended in #14):** the claim's per-candidate lock is `RowLock.SkipLocked`
  (Postgres `for update skip locked`); every other locking read (renew, abandon, complete, run-now,
  pause, definition update, delete) is `RowLock.Wait`. Concurrent claims read the same window in
  the same order, so waiting queued every coordinator behind the first candidate's holder, usually
  only to find it claimed. A skipped row reads as null, which the claim already treated as "next
  candidate" (logged at Debug as held by another unit or deleted); it is handled, not failed, for
  the rethrow above. Skipping is safe for the claim alone: it decides nothing on the skipped row,
  and a row still due after its holder commits is claimed at a later poll; when every candidate of
  the window is held, the claim reports no work and the worker polls again after `PollInterval`.
  Anywhere else a skipped row would read as "not held" or "missing": a renewal would tell its
  worker to abandon a run it owns, a completion would be refused, a management write would report
  the schedule unknown. Measured on Postgres 17 (Testcontainers, 200 due schedules, runs left
  active so the claim is the only locking read, each coordinator claiming back to back, median of
  3): no gain at 1–4 coordinators; at 8, 312 → 480 claims/s; at 16, 215 → 315 claims/s, p95 claim
  latency 66 → 39 ms; the share of busy backends waiting on a lock fell from 47–55 % to 0.
  Since #26 (D34), the claim locks the schedule first like every other unit: its skipping candidate
  read locks the occurrence and its schedule, and a waiting read is each domain's last resort.
- **Clocks (amended in #12):** `ExecutionCoordinator` and `Scheduler` take an `ISchedulingClock`
  (`Pug.Scheduling`), not a `TimeProvider`. Every coordination decision and every time they write —
  due-ness (the candidate read included), misfire classification, lease expiry on claim, adoption,
  renewal and abandonment, the completion lapse check, retry and next-occurrence times, run
  `Started`/`Finished`, registration `NextRun` and the audit `ActionContext` stamps — reads "now"
  through `GetUtcNowAsync( session )` inside its unit, after the row lock where there is one, so a
  lock wait never leaves it stale. Run-now, pause and delete decide nothing by time.
  - **`DatabaseClock` is the default** (`AddScheduling` registers it with `TryAdd`): it calls the
    storage primitive `IDataSession.GetCurrentTimeAsync`, which decides nothing — Postgres
    `clock_timestamp()` (the actual time; `now()` is the transaction's start, which a unit that
    waited on a lock has passed), SQLite `strftime( '%Y-%m-%d %H:%M:%f', 'now' )` (milliseconds,
    stamped UTC per D18). All coordinator hosts then judge leases by one clock, so host clock skew
    can no longer let a host whose clock runs ahead adopt a live run. SQLite's clock is its host's
    own: a SQLite store is single-host in practice. A due-candidate read served by a standby uses
    the standby's clock and its replication lag; that is safe only because every candidate is
    re-judged on the primary, at the primary's time, under its row lock. A forward step of the
    database clock shortens every live lease by the step, so `LeaseDuration` must comfortably exceed
    `HeartbeatInterval` plus any such step.
  - **`TimeProviderClock( TimeProvider )`** is for tests (with `ManualTimeProvider`) and single-host
    deployments. A host registers it as `ISchedulingClock`; a registered `TimeProvider` alone does
    not change the facades' clock. Several hosts on their own clocks are skew-sensitive again:
    `LeaseDuration` must then exceed their skew.
  - The worker keeps its `TimeProvider`: it measures only local durations and stamps
    `WorkerInfo.LastPoll`, which is informational. (#35, D29: its lease deadline is measured on the
    `Stopwatch` from `ClaimedJob.ClaimDuration`, never compared with the coordinator's clock.)
- Run-now refusal, manual-run rules and the occurrence rules: D10, D11, D12.

**Amended (#53, D30):** the execution state moved from the schedule row to occurrence rows. Lock order is
schedule row, then occurrence row. The claim reads one candidate occurrence with `for update skip
locked` and then locks its schedule with `RowLock.SkipLocked`, so it never waits (amended by D34: the claim
locks the schedule first, and waits once per domain as its last resort); renewal locks only
the occurrence; release and report lock the schedule, then the occurrence. `GetScheduleByActiveRunAsync`,
`GetDueCandidatesAsync`, `SetExecutionAsync`, `SetOccurrenceStateAsync`, `SetRunRequestedAsync`,
`SetRunClaimantAsync`, `OccurrenceState`, `CompletionRules` and `RepairExecutionAsync` are gone.

**Amended (#54, D33):** the coordinator's grants are qualified by domain. A shared claim checks
`CLAIM_JOBS` once per domain it tries, outside every unit of work, so the security provider is never
called under a row lock; renewal, release and report read the run's domain in a read unit before
their write unit. The claim's lock modes are unchanged: `SkipLocked` in the claim alone.

## D24 — SQLite self-enlistment, UnitsOfWork, row locks, shared session base (#10; partly supersedes D22)

Microsoft.Data.Sqlite ignores `TransactionScope`, so on SQLite every statement autocommitted (the
`docs/KNOWN-ISSUES.md` entry, #9). Postgres (Npgsql) enlists natively.

- **SQLite sessions enlist themselves** (the Pug.Sal pattern, Sal D15/D19): when a scope is active
  `DapperData` opens a real SQLite transaction on the session and enlists it through
  `EnlistVolatile`. A write unit begins `IMMEDIATE` (the write lock up front, which serializes
  writers: no row lock is needed), a read unit begins deferred. The commit is in phase one
  (`Prepare`), so a failed commit aborts the scope; the session's `Dispose` waits for the
  enlistment. Postgres does not copy it.
- **`UnitsOfWork` (Data.Abstractions):** `Write` is `RequiresNew` + ReadCommitted, `Read` is
  `RequiresNew` + RepeatableRead (a snapshot; a read-only transaction never fails at that level).
  Nothing in the domain layer begins or commits a transaction, and no unit joins a caller's
  `TransactionScope`.
- **Postgres row locks:** a write unit that acts on what it read reads the row with `for update`
  (`RowLock.Wait`; the dialect override `LockingReadClause( RowLock )`). The loser of a race waits
  and then decides on the committed row, instead of failing with `40001` under Serializable (D21,
  D22). The claim alone uses `RowLock.SkipLocked`, `for update skip locked` (D23, #14). SQLite
  maps every mode to no clause: its `IMMEDIATE` write unit holds the database write lock, so there
  is no row contention to wait on or skip, and a claim there waits for a peer's whole unit.
- **Shared `DapperDataSessionBase`** (new `Pug.Scheduling.Data.Dapper`): the SQL, row types,
  `Compose` and the JSON handler are written once. Providers override only the dialect:
  enabled/paused predicate, run-requested predicate, locking clause, current-time expression (#12,
  D23), and SQLite's D18 UTC stamping (`ReadTimestamp`). This replaces the hand-mirrored Postgres session. The due-candidate read is a
  `union` of three bounded branches, one per partial index, because an `or` is a full scan on
  SQLite.
- **Host requirements on SQLite:** WAL journal mode is what makes "reads block nobody" true (a
  deferred read snapshot does not block the writer); without it readers and the single writer
  contend. DbUp must apply `GetSchemaUpgradeScripts()` in group order (schema version, then
  sequence): DbUp sorts by script name, so the tests pass `RunGroupOrder`.
  *Amended by D36:* hosts migrate with the provider's DbUp adapter (`MigrateSchedulingSchema`), which
  sets `RunGroupOrder` from each step's position itself and, on SQLite, sets WAL mode after migrating.
- **D22 corrections:** "SQLite units are not atomic" is false after #10, and the guard and conditional
  adoption are replaced by D23.
- Follow-up: the enlistment now exists in Pug.Sal and here; its home is a shared package (#13).

## D25 — Handlers that ignore cancellation are detached (#10, sub-phase D)

The worker used to await the handler directly, so a handler ignoring cancellation held the worker
past its timeout, past claim loss, and past shutdown.

- The handler runs off the pump; the worker waits for it to finish or for a stop signal (timeout,
  claim lost, host stopping), then cancels it and waits up to `WorkerOptions.CancellationGrace`
  (default 10 s, below the host's 30 s shutdown timeout; zero detaches at once).
- A handler still running after the grace is **detached**: the worker reports TIMED_OUT, or abandons
  without a report on claim loss or shutdown, stops the heartbeat and moves on. The handler and its
  DI scope are disposed when its task ends, exactly once. `WorkerInfo.DetachedJobs` counts them
  (`ActiveJobs` counts attended jobs only).
- **`MaxDetachedHandlers`** (default 2, at least 1): at that many the worker stops claiming and logs
  an Error once, until one ends.
- The invariant is "one *attended* job at a time". **A detached handler may overlap its own retry**
  (D7); `IScheduledJobHandler` documents that handlers must honour cancellation.
- **Guarded cancellation:** timeout, claim loss and shutdown cancel through one guarded `Cancel`, so
  a throwing third-party cancellation callback cannot fault the heartbeat, the pump or the process.
- **`TimerBounds.Maximum`** (2^32-2 ms, about 49.7 days; Abstractions) is the longest duration a
  timer accepts. It is validated on both ends: `Scheduler` rejects a longer `Timeout` (and
  `SchedulerOptions.DefaultTimeout`) with `ArgumentException` (400), and the worker fails a run whose
  claimed timeout is out of range (a remote coordinator is not trusted) rather than letting it stop
  the host. `WorkerOptions` durations are validated likewise (D20).
- **Amended (#35, D29):** the same guard fails a run whose `ClaimDuration` is below
  `SchedulerWorker.MinimumClaimDuration` (1 s) or exceeds `TimerBounds.Maximum`; and a renewal still
  pending is awaited only until the lease deadline, so a hung coordinator no longer delays the detach.

## D26 — Registering on behalf requires CREATE_ON_BEHALF on the owner principal (#16)

The on-behalf check used to be `CREATE` on the schedule object type in the domain, so anyone allowed
to create schedules could create them for **any** principal.

- Registering for an owner who is not the current USER checks **`CREATE_ON_BEHALF`** against a
  `NounQualifier` of `Type = owner.Type`, `Identifier = owner.Identifier`, `Domain =
  definition.Domain` (`ResourceQualifiers.Principal`). The caller needs an explicit grant to act
  for that principal, in that domain.
- **`CREATE` is removed**, not kept alongside: it was used only there. Self-registration still
  needs no grant (owner rule).
- Owner types map directly onto security object types; no mapping table.

## D27 — Graceful shutdown releases the claim (#11)

On host shutdown the worker abandoned its run without telling the coordinator, so the claim stayed
held until the lease lapsed (up to `LeaseDuration`) before a peer could adopt the run.

- **`IExecutionCoordinator.AbandonClaimAsync( run, claimant, worker )`** returns true when the caller
  held the claim and it was released; false when it is not held (adopted by a peer, run finished,
  unknown run, schedule deleted). It never throws `ClaimNotHeldException`: abandoning is best effort.
- **One locked write, same shape as renewal** (D23): lock the schedule by active run, check the
  holder, write the execution with `Expiry = now`. The run, active-run and holder are untouched, so
  the next claim by any worker classifies the run as an adoption (D9) and takes over the same run row
  with its trigger kept. Renewal and abandonment share one helper (`SetHeldLeaseExpiryAsync`); the
  data session stays free of decisions.
- **Completion after abandon.** The abandoned lease is merely lapsed, so the holder's own late
  completion is accepted until a peer adopts the run (the lapsed-but-holder-matches rule, D16/D23),
  and refused with `ClaimNotHeldException` afterwards. Abandoning is therefore safe to attempt even if
  the handler's result is still racing in.
- **New grant `ABANDON_CLAIM`** (`CoordinatorSecurityOperations.AbandonClaim`) on
  `SecurityObjectTypes.ExecutionCoordinator`, qualified by the claimant like the others; skipped for
  an in-process caller with no principal. A remote worker host must be granted it, but a host
  without it merely keeps today's behaviour (the call is refused, logged at Warning, and the lease
  lapses).
- **Transport:** `POST executionCoordinator/JobRuns/{run}/abandonment?claimant=&worker=` answers 200
  with a bool, plus 400 and 403 as for renewal; `ExecutionCoordinatorClient.AbandonClaimAsync`.
- **The worker releases only when the host is stopping and the handler has stopped** (finished, or
  honoured cancellation within the grace) and the claim was not lost. A **detached** handler is still
  running, so releasing would let a peer adopt the run while it executes; its lease is left to lapse
  (D25's overlap is then bounded by the lease, as before). A lost claim holds nothing to release;
  timeouts already report TIMED_OUT, which releases the claim.
- **Best effort, bounded:** the call is limited by `WorkerOptions.AbandonTimeout` (default 5 s,
  positive, within `TimerBounds.Maximum`), logged at Warning on failure, and never throws out of the
  pump. It adds at most that bound to a stopping worker, so keep `CancellationGrace + AbandonTimeout`
  below the host's shutdown timeout.
- **Amended (#35, D29):** the shutdown budget must also allow for a completion report in flight. A
  refusal releases nothing.

**Amended (#53, D30, user decision):** a release finishes the run `ABORTED` and returns the occurrence to
PENDING, due now, **with its attempt given back** (the run did not count). The holder's late report
after a release is refused; the release is sent only once the handler has stopped, so none follows.

**Amended (#53 stage 2, D31):** the release depends on the occurrence's status: IN_PROGRESS returns to
PENDING, due now; PAUSING to PAUSED; CANCELLING to CANCELLED. The run is ABORTED and the attempt
given back in every case.

## D28 — Host-configurable base path and authorization policies per API (#28, #29; amends D15)

D15's first route segments (`schedules`, `executionCoordinator`, `workers`) are now defaults, and a
host may also gate each API with its own authorization policies.

- **One options class per API**, in its WebApi package: `SchedulingEndpointOptions`,
  `ExecutionCoordinatorEndpointOptions` (`Pug.Scheduling.WebApi`) and `SchedulerWorkerEndpointOptions`
  (`Pug.Scheduling.Worker.WebApi`), each with `BasePath` and `AuthorizationPolicies`. Passed to the
  `Map…Endpoints( options? )` call; omitted, today's behaviour. Invalid values throw
  `ArgumentException` when the API is mapped.
- **Defaults live once** in `Pug.Scheduling.WebApi.Models` (`ApiBasePaths`), with the one
  normalization (`Normalize`: trim `/`, non-empty) that server options and clients share, so a client
  and a server given the same base path agree.
- **Each Map method makes a `RouteGroupBuilder`** on the base path, applies the authorization once
  on the group and maps endpoints relative to it; it **returns the group** so the host can add
  conventions. The per-endpoint `RequireAuthorization()` calls are gone.
- **Amended (#34): an authenticated caller with a principal is required whatever the policies.**
  With no `AuthorizationPolicies` the group applies the host's `DefaultPolicy`, as before:
  displacing it would silently drop a stricter one (a required scope claim) and break one bound to a
  non-default authentication scheme. With names, the group requires an inline authenticated-user
  policy (`RequireAuthenticatedUser`) and the named policies, all of which must pass, so a
  permissive named policy cannot admit an anonymous caller; as with any policy object, the
  `DefaultPolicy` is then not applied. Either way the group carries an endpoint filter refusing a
  caller without authentication (401) or without a principal from `ISecurityManager` (403), whatever
  the policies admit — a permissive `DefaultPolicy` included — and even under `.AllowAnonymous()`.
  The filter resolves `ISecurityManager`, so a host mapping these APIs must register one; without
  it every request is a 500. Both live once
  in `Pug.Scheduling.WebApi`'s internal `ApiAccess`, compiled into `Pug.Scheduling.Worker.WebApi` as a
  linked source file, so the worker host still references no server package of the scheduler (D15).
  This is what D16's trust in a missing principal rests on.
- **The policy is a transport gate, not a grant decision.** It narrows who may call the API at all;
  the facades (`Scheduler`, `ExecutionCoordinator`) and, for worker management, the endpoint handlers
  still enforce the ACL grants (D16, D20), so an in-process caller is held to the same rules.
- **Clients** take an optional `basePath` (default from `ApiBasePaths`), normalized and validated alike.
- **`Pug.Scheduling.WebApi` and `Pug.Scheduling.Worker.WebApi` drop net6.0** (net8.0;net10.0) for
  `MapGroup`; the `NET7_0_OR_GREATER` branches are gone. `Worker.WebApi` now references
  `WebApi.Models` (no ASP.NET dependency) for the defaults.

## D29 — The worker's claim lifecycle (#35)

The worker had no model of a claim's life: it treated "I stopped attending" as "I no longer hold it".
Every coordinator failure was logged and carried on. A refused renewal (403) kept the handler running
past its lease, so a peer adopted and ran it concurrently. And after an unreported run the schedule
row still named the worker as holder, so its next poll — at once — adopted the same run (D20), and a
refused or failing completion re-executed it in a tight loop that never used up an attempt.

- **Where it lives (#50):** one claimed job's claim lifecycle — guard, lease deadline, heartbeat, replay,
  report and release — is the internal `Work` class (`Work.cs`); `SchedulerWorker` is the pump.
- **Failure classification**, documented on `IExecutionCoordinator` and applied in the worker's catch
  clauses (no shared helper: the worker is its only consumer):
  - *refused*: `NotAuthorized` (403). It concerns the caller, not the run: a missing grant, or a
    security provider failing closed while its backend is down — the two read the same;
  - *not held*: `false`, `ClaimNotHeldException`, `UnknownRunException`;
  - *unconfirmed*: everything else — 401 `AuthenticationException` (a token may refresh), 5xx,
    network, timeouts, and `ArgumentException`/`InvalidOperationException` (one schedule's bad stored
    data must not pause every worker).
  The Worker project references `Pug.Application.Security.Abstractions` for `NotAuthorized`.
- **The worker knows its lease.** `ClaimedJob.ClaimDuration` is the coordinator's `LeaseDuration`, on
  claim and on adoption. The coordinator requires `LeaseDuration` of at least
  `ExecutionCoordinatorOptions.MinimumLeaseDuration` (10 s, user decision) and at most
  `TimerBounds.Maximum`. The worker's deadline is a `Stopwatch` timestamp taken *before* the
  request + its *window*, `ClaimDuration` − `SchedulerWorker.LeaseTolerance` (500 ms), advanced only
  by a renewal that answers true (from that renewal's own pre-request timestamp). Skew and round trip
  can only move it earlier than the coordinator's. A renewal restarts the full `ClaimDuration`, so
  **every coordinator instance on one store must share one `LeaseDuration`**.
- **The worker's own guard.** A `ClaimDuration` below `SchedulerWorker.MinimumClaimDuration` (twice the
  tolerance, 1 s) or beyond `TimerBounds.Maximum` fails the run unexecuted (D25's guard): a remote
  coordinator of another version is not trusted.
- **Upgrade order: the scheduler (coordinator) hosts before the worker hosts.** An older coordinator
  sends no `ClaimDuration`, which reads as zero, and a new worker fails every run it claims unexecuted.
- **Renewal.** `beat = Min( HeartbeatInterval, window / 3 )` (user decision): even a `HeartbeatInterval`
  at or above the lease leaves a renewal and a genuine retry within each window. The claim is lost
  (`LoseClaim( NotHeld | Lapsed )`, handler cancelled, nothing reported) on false, or at the deadline. When the remaining window is no longer than a beat, the worker waits
  the whole remainder and lapses after it without re-reading the deadline, and a renewal still
  pending when its wait (the remaining window) times out is the lapse itself. Timers work in whole
  milliseconds and may fire a little before the `Stopwatch` deadline; re-reading a tiny-positive
  remainder made the heartbeat spin renewals at the deadline (found in review, 4/20 runs), each of
  which could still land and extend the lease of a run already given up. Other failures, refusals
  included, are logged and retried at the next beat.
- **Completion.** Recorded → done. Not held → Warning, outcome dropped. Anything else, a refusal
  included → retried every `PollInterval` until the lease deadline: past it a peer may adopt the run
  and refuse the report (until then a lapsed holder's report is still accepted, D23). `TIMED_OUT` reports get the same window. (Round
  2 also ended the window at the run's timeout, "since past it the job counts as failed"; that premise
  was false — the coordinator never compares a run with its `Timeout`, it only copies it into
  `ClaimedJob` — so a job finishing near its timeout lost its retries, and was removed in round 3.)
  The last wait is the whole remainder followed by one final attempt (the heartbeat's shape); the
  first attempt is made even past the deadline (a lapsed holder's report is accepted until a peer
  adopts, D23). The report of a claim the worker could not time gets that one attempt only. Then
  Error (naming `REPORT_COMPLETION` when refused) and dropped; nothing is released.
- **Unrecorded successes are replayed, not re-run** (user decision, round 3). A dropped report means
  the run is re-adopted and executed again at the same attempt; for a success that repeats side
  effects for nothing. So the worker remembers every SUCCEEDED outcome it could not get recorded —
  dropped at the lease deadline, answered "not held", or completed after its claim was lost — in a
  `UnrecordedSuccesses` store keyed by occurrence `(Schedule, ScheduledFor)` (the domain's idempotency
  key; normalized to UTC whole microseconds, since Postgres stores microseconds while a first claim
  may carry 100 ns ticks). When the occurrence is claimed again, under any run, the worker skips the
  handler (and the heartbeat) and reports the remembered outcome through the usual `ReportAsync`,
  under the new claim and lease. The entry is removed only once recorded: on "not held" a peer owns
  the run, but if it fails, its retry is the same occurrence and may come back here. An entry whose
  `JobType` or `Payload` changed since is dropped and the job runs (Warning). Failures and
  `TIMED_OUT` are never remembered (running them again is what a retry is for), nor is a detached
  handler's late result. A replay re-sends the original outcome, `Details` included: it is the true
  result of the work done. Remember and forget happen in one place, after the report; a success
  reached after the claim was lost comes back from classification marked `ClaimLost` (never
  reported) and goes through the same block.
  - *Bounds:* `Retention` 24 h from the first remember (on the `TimeProvider`'s timestamp) and
    `Capacity` 1,000, oldest evicted first, both enforced on every call. An occurrence comes back only
    while its run is active; past the bounds, handler idempotency is the backstop, as it always is.
  - *Scope and limits:* in memory, per host, per coordinator instance. `AddSchedulingWorkers` gives
    every group on one coordinator instance (compared by reference) one shared store, so any worker
    of the host replays; a group with its own coordinator factory gets its own, since another
    scheduler's schedule identifiers could collide. A restart, or adoption by another host,
    re-executes: handlers must stay idempotent on `(Schedule, ScheduledFor)`.
- **A single report attempt has no worker-side limit** (user decision): the coordinator's transport and
  store must keep finite timeouts (HttpClient 100 s by default, Npgsql's command timeout 30 s, SQLite's
  busy timeout), and a host's shutdown budget must allow for one attempt in flight. Documented on
  `IExecutionCoordinator`.
- **A host stop during report retries drops the outcome without releasing the claim**: the coordinator
  was not answering, so a release would most likely fail too, and the shutdown would wait out
  `AbandonTimeout` for nothing; the claim lapses with its lease.
- **The pump waits after an unrecorded run** (user decision). After a run whose report was not
  recorded — abandoned, not held, dropped (refused or unconfirmed), or failed for an unusable claim — the
  pump waits `PollInterval` before claiming again, cut short by a state change or the host stopping,
  as after a poll that found nothing. The row may still name this worker as holder, and an immediate
  claim would adopt the same run (D20). Together with the retries above, a run whose reports do not
  get through is claimed again at most once per lease plus `PollInterval` (the pump does not claim
  while retrying), or once per `PollInterval` when a report fails at once (an unusable claim, a proxy
  404 read as an unknown run). A success is then replayed, not executed again; a failure or timeout
  is executed again. After a recorded report the pump polls again at once.
- **Refusals are retried; the worker never pauses itself** (user decision, revising a first design in
  which a refused renewal or completion released the claim and paused the worker with a fault until
  an operator resumed it). The coordinator's check is `ISecurityManager.CurrentPrincipal
  .IsAuthorizedAsync(…)`, and a fail-closed security provider answers "not authorized" while its
  backend is down: a blip would have parked every worker until each was resumed by hand. So:
  - *renewal*: a refusal is unconfirmed — a Warning naming `RENEW_CLAIM`, retried at the beat; at the
    deadline the claim is lost as `Lapsed`, with an Error naming the grant;
  - *completion*: unconfirmed, within the window above; dropped with an Error naming
    `REPORT_COMPLETION`;
  - *claim*: nothing is held or executed, so the worker keeps polling, but at
    `WorkerOptions.RefusedPollRetryInterval` (default 1 min; positive, within `TimerBounds.Maximum`;
    no opt-out to stay idle — an operator who wants that uses `Pause()`) instead of `PollInterval`,
    sparing the coordinator and its security backend. Pause/resume or the host stopping cut the wait
    short. `WorkerInfo.Fault` is `WorkerFaults.ClaimRefused` from the first refusal until a claim is
    answered (with a job or none); one Error per episode, Information on recovery. `Fault` does not
    imply `Paused`, and `Resume()` does not clear it.
- **The cost of a grant that really is missing**, now that nothing stops the worker:
  - without `REPORT_COMPLETION`: each job runs once; its success is remembered, and every later claim
    of the occurrence on this host replays it (a failure is executed again, as any retry would be).
    The occurrence stays claimed — re-adopted once per lease plus `PollInterval` — until granted, and
    the stuck run holds back the schedule's later occurrences meanwhile; once it is recorded, misfire
    handling applies to what elapsed;
  - without `RENEW_CLAIM`: every run longer than the window (`ClaimDuration` − 0.5 s) is cut at the
    deadline and repeated, once per lease plus `PollInterval`, side effects repeated each time. Replay
    does not apply: the handler never finished.
  Operators must alert on the Errors above; the worker recovers by itself once granted.
- **`WorkerInfo.Fault` reflects the last claim that was answered or refused**, dated by `LastPoll`. It
  is not re-evaluated while the worker does not poll, so it may stay `CLAIM_REFUSED` while the worker
  is paused or at its detached limit.
- **Release rule.** An abandoned run whose handler stopped is released only when the host is stopping
  and the claim was not lost. A detached handler is never released (D27); a lapsed or not-held claim
  has nothing to release; a refusal releases nothing.
- **Coordinator adoption is unchanged.** The row cannot tell a restarted holder from a running one;
  only the worker knows, so the fix is the worker's (D9, D20 kept).
- **Client: every failure status throws.** Pug.HttpApiClient 0.6.0's `EnsureSuccessResponse` throws
  only for the statuses it lists and returns the rest (503, 504, 429, 408) as responses, so a 503 on
  completion read as recorded. `ApiFailures.EnsureSuccess` throws `HttpApiRequestException( response )`
  for every raw-response call of both clients (the typed helpers already check). Fixing the default
  upstream is a separate Pug.HttpApiClient issue.
- **Residual risks (accepted):**
  - the `Stopwatch` does not count a whole-system suspend (a VM paused): the worker then overestimates
    its lease until the next answered renewal;
  - a claim lost (lapsed) just as the handler completes is never reported: a success is remembered
    and replayed on this host, a failure is lost and the occurrence runs again;
  - the handler starts without checking whether the claim already lapsed during a slow claim round
    trip; the heartbeat then lapses it at once;
  - a renewal that blocks synchronously, before returning its task, is not bounded by `WaitAsync`.
- **Follow-up (not fixed here): poison completion.** A completion that throws for the schedule's own
  data (a stored zero interval, #33) is *unconfirmed*, so the run is re-executed once per lease,
  forever; the coordinator should complete the run and park the schedule, or cap deliveries per run.

**Amended (#53, D30):** "the next claim adopts the same run" now reads "re-takes the occurrence as a new
run", which uses an attempt. So that a remembered success can still be replayed after a dropped
report, the holder may re-take its occurrence once beyond `MaximumAttempts`; a second re-take beyond
it fails the occurrence. The report window still ends at the lease deadline: until a claim reaches
the lapsed occurrence and puts it back, the holder's report is accepted.

## D30 — Occurrences stored as rows (#53, stage 1)

A schedule's position was a handful of columns on its row (`nextRun`, `attempt`, `occurrence`,
`runRequested`, `activeRun`, `holder`, `leaseExpiry`); everything else was implied. Stage 1 of
issue #53 (design: `docs/design/occurrences.md`) replaces them with rows of an `occurrence` table,
each with its own status, due time, attempt count, lease and last report. Pause, resume and delete
keep their earlier meaning until stage 2; schedules cannot be disabled yet (`enabled` stays true).

- **Schema (user decision):** the packages are unreleased, so versions 1 to 3 are collapsed into one
  fresh version 1 per provider under new script names (`Schedule store: …`), which DbUp's journal
  cannot mistake for the old ones. A database created by the earlier scripts must be dropped and
  recreated; there is no conversion. `ScheduleStoreMigrationTests` and the "stalled under v2" known
  issue are gone. The schedule table keeps `enabled`, `paused` and `lastRun`.
  *Amended by D36:* the rule of editing version 1 under new script names is replaced by unreleased
  plans, which may be edited in place until the first release, and ends at that release: from it, a
  released step never changes, and every schema change is a new plan.
- **The `occurrence` table:** `identifier`, `schedule`, `domain` and `jobType` (copies, so the claim
  selects without reading the schedule; a definition update that changes the job type rewrites the
  copy on the live occurrences it keeps, so concluded ones keep the job type they ran under),
  `scheduledFor`, `dueAt`, `occurrenceTrigger`, `status`, `attempt`, `run`, `holder`, `claimedAt`,
  `leaseExpiry`, `lastResult`, `lastOutcome`, `created`. Unique `(schedule, scheduledFor)`;
  `(schedule, status)`; partial indexes on PENDING `(domain, dueAt)`, `(domain, jobType, dueAt)` and
  `(dueAt)` (the stage-1 domain choice), and on IN_PROGRESS `(domain)`. Statuses are SQL literals from
  `OccurrenceStatuses`, so generic Postgres plans and SQLite match the partial indexes. `leaseExpiry`
  is in no index or predicate and the Postgres table has `fillfactor = 90`, so a heartbeat is a HOT
  update. `scheduleRun` gains `occurrence`.
- **Run and occurrence:** `occurrence.run` names the current run and, with the holder, is the
  authority for renewal, release and report (a run of an earlier claim of the occurrence is refused);
  `scheduleRun.occurrence` is the lookup (run → occurrence by primary keys).
- **Locks:** schedule row, then occurrence row, for every waiting transition; every status change and
  every occurrence insert holds the schedule's lock, which makes decisions on the schedule's other
  occurrences (one run at a time, one live head of the chain; both amended by D32) safe without locking them. The claim never
  waits: per attempt (one write unit each, up to `ClaimCandidates`) it reads one candidate with
  `limit 1 … for update skip locked`, excluding those already tried, then locks the schedule with
  `SkipLocked`; a held schedule or a failing candidate is logged and excluded (D23's isolation kept).
  Renewal locks only the occurrence; release and report lock schedule then occurrence. Pause and
  resume now lock the schedule too.
- **The claim:** works one domain at a time: the domain of the oldest claimable work (the caller's
  own claims first, then the oldest of a lapsed expiry and a due time), until #54's rotation. A domain
  that yields no job (nothing left, or every candidate passed over or failed) is excluded and the next
  one chosen, within the same `ClaimCandidates` budget of candidates examined, so one domain's broken
  or contended work cannot keep the others from being served (D23's isolation across domains), and
  pollers that all land on a domain with one due occurrence move on. The claim throws only when every
  candidate it examined, in every domain, failed. Within a domain: IN_PROGRESS occurrences the caller
  holds or whose lease lapsed, then due PENDING ones oldest first (MANUAL has no priority: user
  decision). **This ordering is the claim's priority rule, and it lives in the SQL** of
  `GetClaimDomainAsync` and the two candidate reads (documented there and on `IDataSession`), because
  it decides which row is read and locked. The SQL pre-filter (`exists` enabled and unpaused schedule,
  `not exists` running sibling) mirrors `ClaimRules.Decide`: own-held ⇒ re-take (allowed once at
  `MaximumAttempts`: user decision); lapsed ⇒ put back to PENDING, due now (FAILED with no attempt
  left), then claimed in due-time order behind work due before it; PENDING ⇒ start, with RETRY when
  claimed before (it has a last run: `Run` is kept by every transition after a claim, while a release
  gives the attempt back to 0), the occurrence's trigger otherwise, MISFIRE when a never-claimed
  non-MANUAL one is late under FIRE_ONCE/RUN_ALL, SKIPPED under SKIP. Every claim
  increments the attempt, clears the last report and inserts a run; re-take and put-back finish the
  previous run `ABORTED` (new `RunResults.Aborted`, user decision), so a null `Finished` keeps
  meaning "running". An aborted run updates the schedule's `LastRun`, like any run that finished; an
  occurrence failed for want of an attempt while PENDING finishes no run and leaves `LastRun` alone.
- **Attempts are one-based** everywhere (`OccurrenceInfo.Attempt`, `ScheduleRun.Attempt`,
  `ScheduledJobContext.Attempt`): the number of claims; "attempt left" is `attempt < MaximumAttempts`;
  backoff after the n-th claim is `Backoff × 2^(n−1)`, as before.
- **Report (`ReportRules.Next`):** success ⇒ COMPLETED; failure with an attempt left ⇒ PENDING, due
  now + backoff; otherwise FAILED. A conclusion creates the next occurrence (`OccurrenceRules.NextAfter`).
  The recurrence's occurrences form one chain per schedule with one live head (amended by D32:
  `OccurrenceRules.HoldsChain`): nothing is created while another live non-MANUAL occurrence exists (it is the head: after a recurrence change, the new
  recurrence's first ends the old chain, whether it is still future or already due), after a MANUAL one
  (it is outside the chain: continuing from it would fork the chain and shift an interval's grid), or
  past `NotAfter`. Otherwise the chain continues after its **latest** scheduled time, concluded
  occurrences included (`GetLatestScheduledForAsync`), so an older occurrence concluding after a newer
  one never steps back onto a scheduled time the schedule already had, which the unique
  `(schedule, scheduledFor)` key would refuse at every report: RUN_ALL steps once from it, possibly into
  the past; FIRE_ONCE/SKIP take the first after now.
- **Release (D27, user decision):** the run `ABORTED`, the occurrence PENDING, due now, attempt given
  back. `uxScheduleRunFire` is therefore unique only among runs that were not `ABORTED`.
- **Run now and definition update:** D10 and D12 amendments. Registration inserts the first
  occurrence in the schedule's unit.
- **Contracts:** `OccurrenceInfo` and `OccurrenceStatuses` (Models); `ScheduleState` loses `NextRun`,
  `RunRequested`, `Attempt` and `Occurrence`; `ScheduleInfo` loses `ExecutionLease` and gains
  `Occurrences` (the live ones, filled by the `Scheduler` reads in one snapshot); `ScheduledJobContext`
  and `ScheduleRun` gain `Occurrence`. `IDataSession` is rewritten (CLAUDE.md lists it); the one new
  dialect hook is `InList`, because Dapper hands Npgsql a list as one array parameter (`= any`) and
  expands it for SQLite (`in`), one parameter per element. `GetOccurrencesAsync` therefore reads its
  schedules in batches of 500 inside the session, so listing a domain with more schedules than
  SQLite's 32,766-parameter limit still works.
- **Verified plans** (Postgres 17, generic plans, 2,000 schedules × 50 concluded occurrences; SQLite
  `EXPLAIN QUERY PLAN`): the domain choice reads `ixOccurrenceInProgress` and `ixOccurrenceOldestDue`;
  the held read `ixOccurrenceInProgress (domain = ?)`; the due read `ixOccurrenceDue (domain, dueAt)`
  or `ixOccurrenceJobTypeDue`; the schedule and sibling checks are primary-key and
  `ixOccurrenceSchedule` probes, under `LockRows` with `limit 1` on Postgres.
- **Known costs (stage 1):** a long-paused schedule's due occurrence stays at the head of the due
  index, so claims scan past it until stage 2 brings the PAUSED status; concluded occurrences
  accumulate until stage 3's retention (outside the partial indexes the claim reads).

**Amended (#53 stage 2, D31):** pause, resume, delete and the claim's pre-filter changed meaning:
- the claim no longer reads the schedule's `enabled`/`paused` flags (the `exists` pre-filter is
  gone): whether an occurrence is claimable is its status, which the management actions keep in
  step with the flags;
- the known stage-1 cost "a long-paused schedule's due occurrence stays at the head of the due
  index" is gone: a paused occurrence is PAUSED, in no claim index;
- `ixOccurrenceInProgress` became `ixOccurrenceRunning`, over IN_PROGRESS, PAUSING and CANCELLING;
- delete is soft; the hard `DeleteAsync` storage primitive stays for retention and tests.

**Amended (#53 stage 3, D32):**
- "one run at a time" became the schedule's **instance limit**: still one run at a time by default,
  up to the domain's `DomainSettings.MaximumInstances` for a schedule with `AllowMultipleInstances`;
  the due read's `not exists` running-sibling pre-filter applies to single-instance occurrences, and a
  count of running siblings against `@maximumInstances` to multi-instance ones;
- "nothing is created while another live non-MANUAL occurrence exists" became
  `OccurrenceRules.HoldsChain`: for a multi-instance schedule only a never-claimed occurrence holds
  the chain, and its first claim creates the next occurrence;
- the known cost "concluded occurrences accumulate until stage 3's retention" is resolved by the
  opt-in retention (D32).

**Amended (#54, D33):**
- the claim's choice of domain ("the domain of the oldest claimable work") is replaced: a dedicated
  claim works in its own domain; a shared claim reads the domains with claimable work in windows from
  the rotation's cursor (`GetHeldClaimDomainsAsync` and `GetDueClaimDomainsAsync`, which replace
  `GetClaimDomainAsync`) and tries them in `RotationRules` order. The priority rule within a domain (own-held, then the oldest lapse, then due time) is
  unchanged;
- a candidate read that finds nothing no longer uses one of the claim's `ClaimCandidates` attempts;
- `ixOccurrenceOldestDue`, the stage-1 domain choice's index, is dropped, and "the domain choice reads
  `ixOccurrenceInProgress` and `ixOccurrenceOldestDue`" under "Verified plans" is history (D33 has the
  new plans).

## D31 — The management actions on occurrence rows (#53, stage 2)

Stage 2 gives pause, resume, delete and the new enable and disable the behaviour of
`docs/design/occurrences.md` (sections 6 rule 3, 7, 8.1–8.4, 8.7, 10), plus the registration state
of issue #17. A design pass found contradictions and gaps in 8.1–8.4 and 8.7; the user decided them
(marked below).

- **Statuses.** `OccurrenceStatuses` gains PAUSED, PAUSING, CANCELLING and CANCELLED. `Live` is
  PENDING, PAUSED, IN_PROGRESS, PAUSING, CANCELLING; `Running` (IN_PROGRESS, PAUSING, CANCELLING) is
  what holds a lease, renews and reports (`OccurrenceRules.IsHeldBy`), and counts for one run of a
  schedule at a time (amended by D32: the schedule's instance limit).
- **Invariants**, kept by every management action under the schedule's lock
  (`ManagementRules`): paused ⇒ no PENDING or IN_PROGRESS; not paused ⇒ no PAUSED or PAUSING;
  enabled and not deleted ⇒ no CANCELLING (a delete leaves the enabled flag as it was); deleted ⇒
  nothing live but CANCELLING; disabled with cancel ⇒ no PENDING or PAUSED; disabled with keep ⇒ no
  live future occurrence. On them the claim decides by status
  alone: the `exists (enabled and not paused)` pre-filter is gone (it would have blocked work a
  disable kept). `ClaimRules.Decide` keeps the job-type check and passes over a PENDING occurrence of
  a paused or deleted schedule as `Inconsistent` (logged at Error, never repaired).
- **Claim, rule 3:** an own-held or lapsed PAUSING or CANCELLING occurrence is `Finish`ed: PAUSED or
  CANCELLED, its run ABORTED, `LastRun` updated, the attempt kept.
- **Report (`ReportRules.Next`):** IN_PROGRESS: COMPLETED / PENDING + backoff / FAILED. PAUSING:
  COMPLETED / PAUSED + backoff / PAUSED (due time unchanged; it fails at its first claim after resume).
  CANCELLING: COMPLETED / CANCELLED / CANCELLED. Only COMPLETED and FAILED are conclusions.
- **Creation:** `OccurrenceRules.StatusFor` (PAUSED while paused, else PENDING) for every occurrence
  created by registration, a definition update, enable, resume or `NextAfter`; `NextAfter` creates
  nothing for a disabled or deleted schedule. Under RUN_ALL, `NextAfter` never steps to a time at or
  before the schedule's last enable (`LastEnabled`): an occurrence a disable kept that concludes after
  the enable must not backfill the disabled period one occurrence at a time (user decision).
- **A recurrence change** (amending D30) deletes every future occurrence never claimed (no run),
  whatever its status, a CANCELLED one included, read with `IDataSession.GetOccurrencesAfterAsync`:
  enable must not revive an occurrence of the old recurrence, and the new recurrence's occurrence at
  the same time would break the unique (schedule, scheduledFor) key.
- **Pause (user decision: always pauses):** PENDING → PAUSED, work kept by a disable included;
  IN_PROGRESS → PAUSING; CANCELLING stays. Records `LastPaused`. A no-op when already paused, so
  `LastPaused` is when the current pause began.
- **Resume (user decisions):** PAUSED → PENDING and PAUSING → IN_PROGRESS, always, even while
  disabled (otherwise a PAUSED occurrence kept by a disable is stranded, and as a live head it blocks
  `NextAfter`). While disabled nothing else happens.
  - FIRE_ONCE and SKIP insert nothing: the claim applies the misfire policy to the released late
    head as stage 1 already does (FIRE_ONCE runs it once as MISFIRE and continues after now; SKIP
    skips it and continues after now).
  - RUN_ALL runs the missed occurrences. They are, oldest first, the PAUSED occurrences of the
    recurrence never claimed and scheduled at or before now (normally the one head), then the
    recurrence's times after the latest existing occurrence up to now, which are inserted, PENDING
    with trigger MISFIRE (`RecurrenceCalculator.GetLatestOccurrences`: arithmetic for an interval; for
    cron, which Cronos 0.11 enumerates only forward, a backward search through doubling windows).
  - The count (user decisions) is how many of the missed occurrences run, most recent first, at most
    the cap. A head the count does not reach is SKIPPED, with a SKIPPED run and `LastRun` recorded as
    the claim's misfire skip records them; a time it does not reach is not inserted. A head claimed
    before always runs and does not use up the count; a head scheduled after now was never missed and
    is never skipped. Example: weekly at 09:00, paused on 6 December with its head on 7 December;
    resumed on 15 December, `occurrences=1` runs 14 December only and `occurrences=2` runs both;
    resumed on 14 December at 08:00, `occurrences=1` runs 7 December.
  - A count is required when the pause (resume time less `LastPaused`'s time) exceeds
    `SchedulerOptions.LongPauseThreshold` (7 days) and anything was missed, or when more were missed
    than `SchedulerOptions.MaximumResumeOccurrences` (1,000; stage 3's per-domain setting replaces it,
    and the option is removed: see D32).
    A count given when nothing was missed is ignored. A missing (when required), negative or too large
    count is an `ArgumentException` (400, parameter `occurrences`) stating the pause's length, the
    threshold and the cap.
  - When no live occurrence of the recurrence remains and nothing was inserted (a count of 0 skipped
    the head), the next one after now is created.
- **Disable** (`keep` false by default): cancel turns PENDING and PAUSED into CANCELLED and IN_PROGRESS
  and PAUSING into CANCELLING; keep cancels only PENDING or PAUSED occurrences scheduled after now.
  Kept work is claimed while disabled and creates no next occurrence. A second disable is a no-op
  whatever its `keep` (user decision): work a disable with keep left can then be cancelled only by a
  delete.
- **Enable (user decisions, design 8.4):** the future occurrences a disable cancelled and that were
  never claimed (CANCELLED, no run) become PENDING again, or PAUSED while paused. This is **the one
  exception to "a terminal status never changes"**: such an occurrence ran nothing, and a disable
  followed soon by an enable must not lose it. One whose time has passed stays CANCELLED, so the
  disabled period is skipped: an hourly schedule disabled at 10:30 and enabled at 10:40 runs 11:00;
  enabled at 11:30, it leaves 11:00 CANCELLED and creates 12:00. Enable creates an occurrence only
  when it revived none and no live non-MANUAL occurrence exists: the next one after both the latest
  occurrence and now, on the recurrence's grid (PAUSED while paused). CANCELLING becomes IN_PROGRESS,
  or PAUSING while paused; while not paused, a PAUSED occurrence becomes PENDING (a safeguard).
  Records `LastEnabled`.
- **Known, negligible risk:** a MANUAL occurrence is scheduled for the clock's time at run-now. If
  that time is exactly a time of the recurrence's grid, a later occurrence of the recurrence at that
  time (from `NextAfter`, enable or a RUN_ALL resume) breaks the unique (schedule, scheduledFor) key
  and its unit fails. With the database clock (microseconds on Postgres, milliseconds on SQLite) this
  is vanishingly rare; a `TimeProviderClock` ticking in whole seconds makes it possible. No guard is
  added (user decision).
- **Soft delete (user decisions):** `deleted` is an `ActionContext` (who, when). IN_PROGRESS and PAUSING
  become CANCELLING (renewals succeed, the report records COMPLETED on success, CANCELLED otherwise);
  PENDING and PAUSED become CANCELLED; nothing is created again. The schedule stays readable by its
  identifier with its runs, and is absent from lists. Every other action is refused with
  `ScheduleDeletedException` (409, `ScheduleDeletedResultInfo { Schedule, Reason = DELETED }`; the
  run-now route's client tells it from a refused run-now by the reason). A second delete is a no-op.
- **Registration (#17):** `RegisterAsync( definition, owner, ScheduleStateRequirement state )`, with
  `{ Enabled = true, Paused = false, NextRun? }`. `NextRun` must be UTC, a whole second (like every
  duration and grid time), within NotBefore and NotAfter,
  and not earlier than now − 2 s on the scheduling clock inside the inserting unit (400 otherwise);
  a disabled schedule with a `NextRun` is refused (user decision: it would have nowhere to wait). The
  first occurrence is at `NextRun` (re-phasing an interval's grid) or the recurrence's first time,
  status from `StatusFor`; a disabled schedule gets none. `LastPaused` and `LastEnabled` take the
  registration's context when registered paused or enabled. Over HTTP the body is
  `ScheduleRegistration { Definition, State }`.
- **Contracts:** `IScheduler.EnableAsync`, `DisableAsync( id, keep )`, `ResumeAsync( id, occurrences )`;
  `SecurityOperations.Enable`/`Disable` (owner rule, then ACL, like PAUSE); routes
  `POST {base}/{id}/enable`, `disable?keep=`, `resume?occurrences=`; `ScheduleState.LastPaused`,
  `LastEnabled`, `Deleted`. `IDataSession` gains `SetOccurrenceStatusAsync`, `SetEnabledAsync`,
  `SetDeletedAsync`; `SetPausedAsync` takes `lastPaused`; `GetSchedulesAsync` leaves deleted schedules
  out. Schema version 1 edited in place (unreleased): `schedule.lastPaused`, `lastEnabled`, `deleted`;
  `ixOccurrenceRunning`.

**Amended (#53 stage 3, D32):**
- the resume cap is the domain's `DomainSettings.MaximumResumeOccurrences` (1,000 by default, from 1
  to 100,000), read in the resume's unit; `SchedulerOptions.MaximumResumeOccurrences` is removed;
- `Running` counts toward the schedule's instance limit (one, or the domain's maximum for a
  multi-instance schedule) rather than for "one run of a schedule at a time";
- `ManagementRules`' chain-head check (enable, resume) is `OccurrenceRules.HoldsChain`, so under
  `AllowMultipleInstances` a running occurrence no longer counts as the head;
- a status change records the occurrence's end (`SetOccurrenceStatusAsync( ids, status, ended )`);
  enable's revival of a CANCELLED occurrence clears it.

## D32 — Several instances, per-domain settings and retention (#53, stage 3)

Stage 3 of issue #53 delivers the rest of the occurrence design (`docs/design/occurrences.md`,
sections 4.3, 5 rule 3, 6 "Instances" and 12; the resolutions are its section 17). The approved plan
decided the shape; the user decided the retention trigger, what "older than" measures, the deleted
schedules' own retention period and the separate administration facade (marked below).

- **Several instances.** `ScheduleDefinition.AllowMultipleInstances` (false by default).
  - **Who holds the chain** is one rule, `OccurrenceRules.HoldsChain( occurrence, definition )`: live,
    not MANUAL, and (flag off) any live status or (flag on) never claimed. It replaces the separate
    checks of `NextAfter`, `ManagementRules`' chain head and the definition update.
  - **Invariant:** a next occurrence is created only by a transition after which nothing holds the
    chain, always after the chain's latest scheduled time.
  - **The chain advances** at a conclusion, a skip or an exhaust, as before, and, with the flag on, at
    the first claim of an occurrence of the recurrence: `ClaimRules.Decide` sets
    `ClaimDecision.AdvancesChain` on a `Start` of a never-claimed non-MANUAL occurrence, and the
    coordinator runs the creation step a conclusion uses (`AdvanceChainAsync`, shared). A RUN_ALL
    backlog is worked through concurrently.
  - **The instance limit** at the claim: running others (IN_PROGRESS, PAUSING, CANCELLING, MANUAL
    ones included) at or above the limit (1, or the domain's `MaximumInstances` with the flag on) ⇒
    `PassOver`. A lowered limit stops no run; it only refuses new starts until fewer run. The domain's
    settings are read once per claim unit, a plain read, never skip-locked.
  - **Toggling** (plan decision): turned on by a definition update while the current occurrence runs,
    `DefinitionRules.Update` moves the chain on at once (`NextAfter` with no current occurrence) when
    nothing holds it, so concurrency starts now rather than after the run. Turned off, nothing is
    created and nothing stopped; the next occurrence waits until no run is left.
  - **Pre-filter:** `occurrence.allowMultipleInstances` is copied from the schedule like `domain` and
    `jobType`; `SetOccurrencesJobTypeAsync` became `SetOccurrenceCopiesAsync`, rewriting both copies
    on every occurrence a definition update keeps that can become live: the live ones and the
    revivable ones (`OccurrenceRules.IsRevivable`: CANCELLED, never claimed, scheduled after now),
    since a revived occurrence with an old job type would never be claimed and would stall the chain
    (found in review). Both claim reads, the domain choice and the due read, keep the `not exists`
    running sibling for single-instance occurrences and, for multi-instance ones, compare the count of
    running siblings with `coalesce( (select d.maximumInstances from domainSettings d where d.domain =
    o.domain), @defaultMaximumInstances )`, the caller passing `DomainSettings.DefaultMaximumInstances`.
    The pre-filter thus mirrors the rule exactly: a domain whose due work is all at its limit is never
    chosen (a coarser first version let such a domain use up the claim's `ClaimCandidates`, found in
    review). The coordinator still reads the settings and passes the effective limit to
    `ClaimRules.Decide`, the authority.
  - **Unchanged:** `ReportRules`; run now (one MANUAL PENDING or PAUSED occurrence); re-take,
    put-back and finish; the worker's replay of unrecorded successes, keyed by
    `( Schedule, ScheduledFor )`, which is unique per occurrence; D20's re-take, because the held read
    runs first.
- **Per-domain settings.** The `domainSettings( domain, maximumInstances, maximumResumeOccurrences,
  lastUpdate )` table; a null column or a missing row means the default.
  - **Defaults are constants** on the `DomainSettings` model (plan decision): 3 instances and 1,000
    resume occurrences, since every host sharing a store must agree on them, as on the clock.
    `SchedulerOptions.MaximumResumeOccurrences` is removed; `LongPauseThreshold` stays a host option.
  - **Bounds** (plan decision): `MaximumInstances` 1 to 100; `MaximumResumeOccurrences` 1 to 100,000
    (`DomainSettingsRules.Validate`; `ArgumentException`, 400, parameter `settings`).
    `DomainSettingsRules.Effective` fills the defaults in.
  - **Storage:** `IDataSession.GetDomainSettingsAsync( domain )` (plain read) and
    `SetDomainSettingsAsync( settings )`, one upsert statement (`insert … on conflict (domain) do
    update`) on both providers.
  - **Facade** (user decision): `ISchedulingAdministration` (`GetDomainSettingsAsync`,
    `SetDomainSettingsAsync( DomainSettings )`), implemented by `SchedulingAdministration :
    SchedulerBase` and registered by `AddScheduling`. Security operations
    `AdministrationSecurityOperations.GetDomainSettings`/`SetDomainSettings` (`GET_DOMAIN_SETTINGS`,
    `SET_DOMAIN_SETTINGS`) on `SecurityObjectTypes.SchedulingDomain` (`SCHEDULING_DOMAIN`), qualified by
    the domain; no owner rule. A domain never configured reads back with null values; no domain is
    unknown, so nothing answers 404.
  - **HTTP:** `MapSchedulingAdministrationEndpoints( SchedulingAdministrationEndpointOptions )`,
    `GET` and `PUT {base}/settings?domain=`, base path `ApiBasePaths.SchedulingDomains`
    (`schedulingDomains`); the PUT body is `DomainSettingsRequest` (WebApi.Models); the same
    `ApiAccess` gate and `FacadeResults` translation as every API. Client:
    `SchedulingAdministrationClient`, failures through `ApiFailures`. The domain is a query value, as
    in `GET schedules?domain=`, not a route segment: ASP.NET Core does not decode an escaped `/` in a
    route value, so a domain holding `/` could not be addressed. A missing or blank domain is 400.
  - **Resume:** `ManageAsync` reads the domain's settings inside its unit and passes the effective cap
    to `ManagementRules.Resume`.
- **Retention.**
  - **Trigger** (user decision): `IScheduleRetention.RemoveExpiredAsync( CancellationToken )`,
    implemented by `ScheduleRetention`, and an opt-in hosted service registered by
    `AddScheduleRetention( ScheduleRetentionOptions )` that sweeps at start-up and then `Interval` after
    each sweep ends. In-process only: no route and no security operation. The hosted service,
    `ScheduleRetentionService`, lives in `Pug.Scheduling.Services` (#62; user decision): public, so a
    host that wires its own hosted services constructs it itself, and the home of every hosted service
    of the framework; `Pug.Scheduling.DependencyInjection` only registers it.
  - **Options:** `ScheduleRetentionOptions { RetentionPeriod = 30 days, DeletedScheduleRetentionPeriod
    = 90 days, Interval = 1 hour }` (plan decision), with `Validate()`: both periods at least 1 day, the
    interval positive and within `TimerBounds`.
  - **Age** (user decision): measured from when the occurrence ended, the new `occurrence.ended`
    column, set when it enters `OccurrenceStatuses.Terminal` (COMPLETED, FAILED, CANCELLED, SKIPPED).
    The C# callers decide it (`OccurrenceRules.EndedAt`): `UpdateOccurrenceAsync` writes
    `OccurrenceInfo.Ended`, `SetOccurrenceStatusAsync( ids, status, ended )` takes it; enable's revival
    clears it.
  - **One sweep:** a plain read pages through the schedules with occurrences that ended before the
    cutoff (`GetSchedulesWithEndedOccurrencesAsync`, identifier order, so a schedule that keeps rows is
    read once per sweep); per schedule, batches of 500. Each batch is decided first on a plain read of
    the ended occurrences older than the cutoff and the chain's latest time (`RetentionRules.Removable`);
    only when it finds something removable does a write unit lock the schedule (`RowLock.Wait`), read
    and decide again, then `DeleteRunsAsync( occurrenceIds )` and `DeleteOccurrencesAsync`. So a
    schedule whose old rows are all kept is never locked (found in review). The rows a batch keeps are
    excluded from the next batches (`GetEndedOccurrencesAsync( …, excluded, limit )`), so kept rows at
    the head of the order never hide removable ones. One schedule's failure is logged at Error with its
    identifier and the sweep moves on; cancellation ends it.
  - **Never removed:** live occurrences; the chain's latest non-MANUAL occurrence (removing it would
    let `NextAfter`, enable or a RUN_ALL resume re-create a removed `( Schedule, ScheduledFor )` and run
    its work again); future, never-claimed CANCELLED occurrences (enable revives them); the
    schedule's `LastRun`, on the schedule row.
  - **Deleted schedules** (user decision: their own retention period): a second step pages through the
    deleted schedules (`GetDeletedSchedulesAsync`); one deleted before the deleted-schedule cutoff is,
    decided first on a plain read of its live occurrences and then again under its lock
    (`RetentionRules.ScheduleRemovable`: nothing live, a CANCELLING run keeping it), removed with all its runs and occurrences by the
    existing `DeleteAsync`. How long ago it was deleted is read from `ScheduleState.Deleted` in C#, not
    filtered in SQL: the mark is stored as JSON. Design section 4.2 is amended (section 17).
- **Schema:** the collapsed version 1, under new script names (`Schedule store, stage 3: …`) on both
  providers: `schedule.allowMultipleInstances` (not null, default false) and `ixScheduleDeleted`
  (`identifier`, where `deleted is not null`); `occurrence.allowMultipleInstances` and
  `occurrence.ended` with `ixOccurrenceEnded (schedule, ended) where ended is not null`;
  `ixScheduleRunOccurrence` on `scheduleRun(occurrence)`; the `domainSettings` table. A database
  created by earlier scripts must be dropped and recreated. Heartbeats stay HOT updates: `leaseExpiry`
  is still in no index.
- **Verified plans** (Postgres 17, generic plans, 2,000 schedules × 50 occurrences; SQLite
  `EXPLAIN QUERY PLAN`): the due read stays on `ixOccurrenceDue (domain, dueAt)` (or
  `ixOccurrenceJobTypeDue`) under `LockRows` with `limit 1`, both sibling subqueries
  `ixOccurrenceSchedule` index-only probes, the domain's limit a one-row `domainSettings` lookup
  evaluated only for multi-instance candidates; the domain choice on `ixOccurrenceOldestDue`, with the
  same subqueries; one
  schedule's ended occurrences on `ixOccurrenceEnded (schedule = ?, ended < ?)` (an index on `ended`
  alone was planned as a scan of every ended row, hence the schedule first); runs by occurrence on
  `ixScheduleRunOccurrence`; deleted schedules on `ixScheduleDeleted`. The candidate-schedule read
  walks `ixOccurrenceSchedule` in schedule order with `ended` as a filter; acceptable for a
  background sweep.

**Amended (#54, D33):** the pre-filter's instance limit and running-sibling checks are shared by the new
domain reads (`GetHeldClaimDomainsAsync`, `GetDueClaimDomainsAsync`), which replace the domain choice;
"the domain choice on
`ixOccurrenceOldestDue`" under "Verified plans" is history. A shared claim's reads also leave out work a
`DomainExclusion` covers. The exclusions are not part of `domainSettings`, as section 17 of the
occurrence design had planned: they live in their own table.

## D33 — Claims partitioned by domain (#54)

A schedule's domain is, in practice, a tenant. Until #54 the claim chose the domain of the oldest
claimable work, so one tenant's backlog held every claim until it was cleared, every coordinator
competed for the same rows, and a tenant could not run worker hosts that claim only its own work.
Design: `docs/design/domain-partitioned-claims.md` (its section 14 records the resolutions). The user
decided the grants' qualifier and the "any domain" grant, the domain read before renew, release and
report, the exclusion listing's `OldestDue`, and that a shared claim is never refused for missing
grants (marked below); the approved plan decided the rest, open to objection at review (marked "plan
decision"). A review of the first implementation added the windows of the rotation, the cap of the
missing-grant log, and the refusal of empty exclusion query values (marked "review").

- **The claim contract.** `IExecutionCoordinator.ClaimDueJobAsync( claimant, worker, jobType, domain )`,
  `JobRunClaimRequest.Domain` (the endpoint maps an empty one to null), `WorkerOptions.Domain` (null,
  or not blank) and `WorkerInfo.Domain`. A blank domain is an `ArgumentException`. The client and the
  worker pass it; the worker's log lines name it, or `shared`.
- **A dedicated claim** (a domain named) checks `CLAIM_JOBS` in its domain once, and is refused
  (`NotAuthorized`) without it. It then runs the per-domain attempts of D30 in that domain only: no
  domain list, no cursor, no exclusions.
- **A shared claim** (no domain named) reads, in one read unit, the domains of the running occurrences
  the caller holds or whose lease lapsed (`IDataSession.GetHeldClaimDomainsAsync`, the running
  statuses' small index, with whether the caller holds one there) and the first **window** of the
  domains with due work (review): at most `ClaimCandidates` of them, from the rotation's cursor on,
  wrapping round to the first domain within the same statement when the domains after the cursor end
  first (`GetDueClaimDomainsAsync( …, after, wrap, limit )`). A first version read the wrapped part with
  a second statement or unit; with one busy tenant the cursor usually sits on the last domain with work,
  so every poll paid for it, which cost about a fifth of the throughput in the measurement. It tries the domains it knows in the order
  `RotationRules.Next( domains, cursor, tried )` gives:
  - the domains where the caller holds a running occurrence first, so a restarted worker re-takes its
    own work at once (D20). Choosing one is no turn of the rotation: the cursor stays;
  - then the rotation: the first untried domain after the cursor, wrapping round. Domains are ordered
    by ordinal comparison in C#, not by the database's collation.
  For each domain it checks `CLAIM_JOBS` outside any unit of work (the security provider is never
  called under a row lock), then runs the held-then-due attempts of D30 in it. A domain that yields
  no job is left for the next. When every known domain was tried, it reads the next window from the
  last domain the previous one returned, wrapping round to the first domain at the end, until it has
  gone round once. So no claim reads every tenant at once (every recurring schedule keeps a future
  PENDING head, so every tenant is in the PENDING index), and a claim still reaches a domain with work
  it may take further on, unless its attempts run out. A window reads the domains from its start in
  the store's collation, while `RotationRules` orders the domains it knows ordinally: under a
  non-ordinal collation the order across windows can differ slightly from ordinal, which changes the
  order domains are offered in, never whether they are reached.
- **A shared claim is never refused for missing grants** (user decision). A domain the claimant is not
  granted is skipped and logged, and the claim answers no job (null) even when every domain it tried
  was ungranted. A claimant granted nowhere therefore shows only through the missing-grant Errors,
  never as `WorkerInfo.Fault = CLAIM_REFUSED`, and its worker keeps polling every `PollInterval`. A
  dedicated claim is still refused (`NotAuthorized`) when its one domain is not granted.
- **The cursor** (plan decision: a rotation per coordinator instance is fair enough) is a field of the
  coordinator, a singleton: one entry per job-type filter of shared claims (the empty string for any
  job type), holding the last domain the rotation offered. It is read and moved under a `lock` around
  the pure `RotationRules.Next` only, and moved when its domain is offered, before the claim tries it,
  so concurrent claims are offered different domains. Each instance rotates on its own; a restart
  starts afresh. Every instance cycles through every domain with work, so no domain starves; a stored
  "last served" time per domain stays in reserve.
- **Attempts** (plan decision, amended by review): a domain refused for lack of a grant and a candidate
  read that finds nothing use none of the claim's `ClaimCandidates` attempts. A candidate examined, a
  failed attempt, and every window read after the first use one, so a claim that finds no work it may
  take (a caller granted nowhere, or a long run of refused domains) reads a bounded number of windows
  and calls the security provider for a bounded number of domains.
  Since #26 (D34), only failed candidates and windows after the first count against `ClaimCandidates`,
  and misfire skips have limits of their own.
- **The missing-grant log** (plan decision): a shared claim that skips a domain for a missing
  `CLAIM_JOBS` logs an Error once per (claimant, domain), naming both and the grant, then Debug while it
  stays missing, and Information when a claim finds it granted again. The pairs are kept in a
  `ConcurrentDictionary`, **capped** (review) at `ExecutionCoordinator.MissingGrantLogCapacity`
  (10,000): the claimant is the caller's to name, so a remote caller naming ever new claimants could
  otherwise grow it without bound. Once full, one Error says further missing grants are logged at Debug
  until an entry is removed (a grant appearing); concurrent claims may each add one entry past the
  count's check, so it may exceed the cap by the claims in flight.
- **Exclusions.** A `domainExclusion( domain, jobType, added )` row (a null `jobType`: every job type;
  `added`: an `ActionContext` as JSON) leaves the domain's work of that job type to its dedicated
  claims. It is not a permission. The unique expression index `uxDomainExclusion ( domain, coalesce(
  jobType, '' ) )` keeps one exclusion per job type and one of every job type; adding is `insert … on
  conflict do nothing`, so it is idempotent and keeps the first record.
  - **In the claim:** the domain reads and both candidate reads apply the exclusions to shared claims
    only (`applyExclusions`), as a pre-filter by the occurrence's job-type copy, and never to the
    caller's own running occurrence. The rule decides: a shared claim reads its domain's exclusions
    inside its unit, as a plain read like the settings, and `ClaimRules.Decide` passes over work an
    exclusion covers, judged by the schedule's job type as locked.
  - **A shared worker re-takes its own held occurrence in an excluded domain** (plan decision): the
    replay of an unrecorded success (D29) depends on that re-take. A lapsed claim of another worker in
    an excluded domain is left to the domain's dedicated claims. Grants are checked on a re-take as on
    any claim.
  - **Management** on `ISchedulingAdministration`: `GetDomainExclusionsAsync( domain = null )`,
    `AddDomainExclusionAsync( domain, jobType )`, `RemoveDomainExclusionAsync( domain, jobType )`, both
    writes idempotent; the security operations `GET_DOMAIN_EXCLUSIONS`, `ADD_DOMAIN_EXCLUSION` and
    `REMOVE_DOMAIN_EXCLUSION` on `SCHEDULING_DOMAIN`, qualified by the domain, no owner rule. Without a
    domain, the listing reads every exclusion in one read unit and keeps the domains the caller is
    granted, each checked once after the unit ended. The job type is not checked against the registry
    (plan decision), so an exclusion may precede its job type. Routes: `GET`, `PUT` and `DELETE
    {base}/exclusions?domain=&jobType=` (an omitted job type: every job type; the domain is optional on
    `GET`); client methods on `SchedulingAdministrationClient`. Only an omitted value means "every job
    type" or "every domain" (review): an empty one reaches the facade as it is and is refused (400,
    `ArgumentException` through the client), as in-process, rather than widening the exclusion. The
    claim's `JobType` and `Domain` keep mapping an empty value to null, as they did before.
  - **Visibility** (user decision): each listed exclusion carries `OldestDue`, the due time of the
    oldest due PENDING occurrence it covers, read at the scheduling clock's time in the listing's unit.
    Excluded work that no dedicated group claims is never claimed; the docs warn of it, and an old
    `OldestDue` shows it.
- **Grants** (user decision). `CLAIM_JOBS`, `RENEW_CLAIM`, `ABANDON_CLAIM` and `REPORT_COMPLETION` are
  checked on `{ Domain, Type = EXECUTION_COORDINATOR, Identifier = claimant }`
  (`ResourceQualifiers.ExecutionCoordinator( claimant, domain )`). A dedicated host is granted per
  domain, on the full qualifier (domain, `EXECUTION_COORDINATOR`, claimant). A shared host's grant for
  any domain is the security provider's to express. Pug.Authorized falls back from the exact object
  (domain, type, identifier) to the type in the domain (domain, type, no identifier), then to the
  operation in the domain on no type (domain, no type, no identifier), which lets a host act as **every
  claimant in that domain**, and last to the operation on no object, which covers **every domain and
  every claimant**: that last is the shared host's grant (documented in the README and the host and
  workers skills). Renew, release and report read the run's domain in a read unit of
  their own, check the grant, then run their unchanged write unit (user decision); a domain never
  changes, so reading it outside the transition's lock is safe. A run that does not exist has no
  domain and is answered as before (not held, or `UnknownRunException`) without a check. Accepted
  consequence (review): a caller with no grant can tell an existing run identifier from an unknown one.
  The behaviour is kept because the worker's handling of "not held" depends on it, and run identifiers
  are random. An in-process
  caller (no principal) is not checked and pays no extra read.
- **Storage.** `IDataSession.GetHeldClaimDomainsAsync( now, holder, jobType, applyExclusions )` and
  `GetDueClaimDomainsAsync( now, jobType, defaultMaximumInstances, applyExclusions, after, wrap, limit )`
  replace stage 1's `GetClaimDomainAsync`. The held read uses `ixOccurrenceRunning`. The due read walks
  the distinct domains of `ixOccurrenceDue` from `after`, and with `wrap`, in a second scan joined by
  `union all`, from the first domain (its rows marked `FromFirst`), each with a recursive loose index
  scan (one
  `min( domain )` step per domain, written as scalar subqueries because SQLite allows no `limit` in a
  compound member) and probes each for one due candidate, so D32's instance-limit pre-filter is kept.
  The probe is a scalar subquery with `limit 1`, not `exists`, which Postgres may turn into a semi join
  reading every PENDING row of the domain (found by the measurement, below). Both providers produce a
  recursive query's rows as the outer query asks for them, and the outer `limit` stops asking at the
  limit-th domain with due work, so one read visits the domains from `after` to that one, and the scan
  from the first domain runs only when the first scan ended early (checked on both providers with 300
  domains: 99 steps to reach the second qualifying domain after `t000`, the wrapped scan never executed;
  from `t250`, 49 steps to the end, then 50 from the first domain). The rows come in the
  recursion's order, ascending in the store's collation, which the next window continues from; an
  `order by` would make the outer query read the whole recursion first. The candidate reads take `applyExclusions`. New primitives:
  `GetDomainExclusionsAsync( domain?, dueBy? )` (`OldestDue` only with `dueBy`, so the claim's plain read
  computes none), `InsertDomainExclusionAsync`, `DeleteDomainExclusionAsync( domain, jobType? )` (the
  `is null` or `= @jobType` form chosen in C#). The new script of version 1 on both providers,
  `Schedule store, #54: domain exclusions`, creates the table and drops `ixOccurrenceOldestDue`, which
  had no other reader. (Since D36 the schema never creates `ixOccurrenceOldestDue`, so the
  `domain-exclusions` plan drops nothing.) The listing's `OldestDue` subquery is the store's second query mirroring a rule,
  beside the claim's reads: it states the exclusion's coverage that `ClaimRules.Decide` decides
  (documented on `IDataSession.GetDomainExclusionsAsync` and in its SQL).
- **Verified plans** (Postgres 17 generic plans, 2,000 schedules × 50 occurrences over 20 domains, two exclusions; SQLite
  `EXPLAIN QUERY PLAN`): the held domains' read uses `ixOccurrenceRunning`; the due domains' first
  `min( domain )` and each step are one-row index-only scans of a PENDING partial index (`domain > ?`);
  each domain's probe is a `limit 1` scan of `ixOccurrenceDue` (or `ixOccurrenceJobTypeDue` with a
  job-type filter) by due time, with the running-sibling checks as `ixOccurrenceSchedule` index-only probes, the
  domain's limit a `domainSettings` lookup and the exclusions a `domainExclusion` lookup by domain
  (`uxDomainExclusion` on SQLite; a sequential scan of the few rows on Postgres). The candidate reads keep
  D32's plans under `LockRows` with `limit 1`, plus the exclusion lookup. The listing's `OldestDue` is a
  `limit 1` scan of `ixOccurrenceDue`. On SQLite, `insert … on conflict do nothing` with no conflict
  target honours the expression index: a second add keeps the first row.
- **Measurement** (the method of #14, PR #25: a throwaway harness, not committed, on Postgres 17 in Testcontainers
  with the database clock; N coordinator instances claim back to back, each claim as a worker number of
  its own, runs left active, until every claimable occurrence is claimed; median of 3 runs). Workload: 20
  domains, `tenant-00` with 2,000 occurrences due 2 h ago, the 19 others with 5 each due 1 min ago.
  "Empty before the last" counts claims that returned no job while claimable work remained; "small
  domains served by" is the claim at which the last of the 19 small domains was first served.

  | version | N | claims/s | p50 / p95 ms | empty before the last | small domains served by claim |
  |---|---|---|---|---|---|
  | 74b049a | 1 | 58 | 9.2 / 32.9 | 0 | 2,019 |
  | 74b049a | 4 | 125 | 33.9 / 52.4 | 0 | 2,073 |
  | 74b049a | 8 | 150 | 54.7 / 74.0 | 0 | 2,091 |
  | 74b049a | 16 | 147 | 105.1 / 174.1 | 4 | 2,091 |
  | 74b049a | 32 | 139 | 214.5 / 393.4 | 14 | 2,091 |
  | #54 | 1 | 103 | 9.4 / 12.0 | 0 | 20 |
  | #54 | 8 | 428 | 18.2 / 23.8 | 2 | 99 |
  | #54 | 32 | 405 | 71.5 / 130.3 | 8 | 123 |

  The #54 rows are the final implementation, with the windows of the review. Before the review, with
  one statement reading the held and the due domains together and no windows, the branch measured 123,
  509 and 475 claims/s at N = 1, 8 and 32 (395 and 514 at N = 4 and 16): the separate held read and the
  window cost about 15 % of the throughput at each N, which is attributed to the extra statement per
  claim rather than measured. A re-run of the baseline binary gave 58 and 126 claims/s at
  N = 1 and 4 again, so the machine did not change between the runs. With `tenant-07` excluded (shared
  claims only), or its claimant not granted there, the numbers are within about 10 % of these, `tenant-07`
  is never claimed, and no claim is refused. Empty claims stay within N − 1 at every N, which is what
  the tail alone accounts for (each of the N claimers can find the last rows held by its peers once);
  the harness counts them but does not record which rows remained at each one. The baseline served the
  19 small domains only after the whole 2,000-occurrence backlog; the rotation serves each within about the
  first 120 claims. The first run of the harness found that Postgres planned the domain list's `exists`
  probe as a merge semi join reading every PENDING row of `tenant-00` whenever another domain still had
  PENDING work (throughput flat near 130 claims/s from N = 4, as on the baseline, whose domain choice
  has the same shape); the probe became a scalar subquery with `limit 1`, which Postgres never pulls up
  into a join, and the table above is after that change. Runs left active make every due read scan the
  running statuses' index (about 2,000 rows by the end): a cost of the method, the same in both
  versions, that a deployment, with about one running row per worker, does not have. In that first
  implementation the ungranted variant saw a few claims (1 to 3 per run from N = 4) refused
  (`NotAuthorized`) when the only domain left with work was the ungranted one; since the user's decision
  that a shared claim is never refused for missing grants, those claims answer no job.
- **Tests.** Pure: `RotationRulesTests` (start, wrap, a cursor whose domain left, tried domains,
  own-held first, ordinal order) and the exclusion cases of `ClaimRulesTests`. On both providers:
  `DomainPartitionedClaimsTests` (dedicated claims, the rotation's order, a rotation per job type, a
  dedicated claim leaving the rotation alone, concurrent shared claims spreading over the domains, an
  excluded domain, an exclusion of one job type, an own-held re-take in an excluded domain, an
  ungranted domain skipped with one Error, a shared claimant granted no domain getting no job while a
  dedicated one is refused, the capped missing-grant log, a claim reaching due work beyond the first
  window and wrapping round to it, renew, release and report with and without the run's domain grant)
  and the exclusion cases of `SchedulingAdministrationTests` (idempotency, a null job type, `OldestDue`,
  grants, validation). HTTP and client (SQLite): the claim's domain, the exclusion routes with their 400
  and 403 answers, an empty job type or domain refused rather than read as omitted, the filtered
  listing. Worker: `Validate()`, `WorkerInfo.Domain`, the domain on every claim. The test double
  `TestAuthorizations` falls back as Pug.Authorized does ((domain, type, identifier), then (domain, type),
  then (domain), then no object); the coordinator grants of the HTTP tests are on the full qualifier, so
  the tests refusing a worker that acts as another claimant prove an isolation a real host can
  configure. Tests that relied on a shared claim being refused, or on an unknown run being checked, now
  use a dedicated claim or a real run.

## D34 — One lock order; the claim skips, then waits once; what its tries count (#26)

Issue #26 asked whether a claim still returns no job while work is due, now that occurrences are rows
(D30) and claims are partitioned by domain (D33). It asked for a measurement under many simultaneous
claims, and for a deterministic test in which every candidate a claim may examine is taken while due
work remains beyond it. Draft pull request #60 went through three designs; this decision records the
last, with the user's decisions marked.

- **The cause found first.** Within a domain, a claim examined one candidate occurrence per try, oldest
  due first, up to `ClaimCandidates` (10) tries, locking the occurrence and then its schedule's row,
  both with `skip locked` (D23). The claim chooses occurrence by occurrence but contends schedule by
  schedule: while another unit held schedule S's row (a peer's claim of S, a report of S, a management
  write), each of S's due occurrences the claim read failed the same way, one try each. With ten or
  more adjacent due occurrences of S (after a RUN_ALL resume, or with several instances allowed) ahead
  of other work, the claim used every try on S and returned no job. #60's first version left a held
  schedule out of the claim's later reads (`excludedSchedules`); this decision replaces it.
- **One lock order** (user decision). Every unit locks rows schedule first: the management actions
  (`Scheduler.InLockedUnitAsync`), report, release on shutdown and retention lock the schedule, then
  its occurrences; renewal locks the occurrence alone; registration only inserts. The claim was the one
  exception (occurrence, then schedule), and that exception was why it had to skip: waiting could
  deadlock with a management write holding the schedule and updating the occurrence. The schema has no
  foreign keys or triggers, so no unit takes locks it does not name. Now the claim's candidate reads
  (`IDataSession.GetHeldClaimCandidateAsync`, `GetDueClaimCandidateAsync`) join the candidate's
  schedule and lock it in the read itself:
  - **The skipping read** (`RowLock.SkipLocked`, Postgres `for update of o, s skip locked`) locks the
    occurrence's row and its schedule's row, and passes over a candidate when either is held. It never
    waits, so it cannot be part of a cycle in whatever order Postgres takes the two locks. Locking the
    occurrence matters: Postgres re-checks a row it had to follow to a newer version only for the
    locked relations, so a candidate a peer has just claimed fails the PENDING filter inside the read,
    and the read moves on to the domain's next candidate. A first version of this design locked only
    the schedule; stale candidates then cost a try each (161 to 1,297 "no longer qualifies" pass-overs
    per measured run, throughput down by up to a third). The occurrence the skipping read returns is
    current, so the claim decides on it directly.
  - **The waiting read** (`RowLock.Wait`, `for update of s`) locks only the schedule's row and waits
    for it, then the claim reads the occurrence again with `RowLock.Wait`: the joined occurrence may be
    stale after the wait. It runs in a unit of its own that holds nothing yet: a skipping read over a
    join can keep the locks it took on both rows of a candidate it then skipped (verified on Postgres
    17: a peer's commit made the candidate fail the filter after it was locked), and waiting for a
    schedule while holding such an occurrence could deadlock with that schedule's management write.
    The skipping unit itself never waits after its read, so its leftover locks close no cycle.
  The pick still skips (#14, D23): every claim's read starts at the same oldest candidate, so waiting
  there would queue every coordinator behind one holder. Checked by hand on Postgres 17 with a peer
  committing between the read's snapshot and its lock: a candidate that no longer qualifies is skipped
  inside the read, and one that still qualifies is returned in its newer committed version, so deciding
  on the skipping read's occurrence without reading it again is safe; on SQLite the write unit holds
  the database's write lock from before the read.
- **The last resort** (user decision, superseding an earlier "no retry within the claim"). After a
  candidate is claimed by a peer or no longer qualifies, the claim moves on to the domain's next
  candidate in due order; nothing walks one schedule's occurrences. When a skipping read finds no
  candidate, everything left in the domain is held right now, and the claim makes one waiting read,
  once per domain, for dedicated and shared claims alike. What it reads is decided as usual (a peer's
  claim, now committed, makes it a pass-over), and the claim goes back to skipping reads; when the
  waiting read finds nothing, the domain's turn is over. The wait lasts the holder's unit plus those of
  earlier waiters for the same row (claims queue at the end of a busy domain); for a shared claim it
  delays its turns in later domains. No `lock_timeout` bounds it (the measured p95 latency stayed within
  about 10 % of `develop`'s).
- **What a claim's tries count** (user decision). `ClaimCandidates` now counts only a candidate whose
  unit failed, each candidate `ClaimRules.Decide` finds inconsistent (PENDING on a paused or deleted
  schedule), and each window of domains read after the first: the symptoms of a defect (a broken row,
  a management action that left a status out of step) or of a misconfiguration (a claimant granted in
  few of many domains), which the count keeps cheap. A defect the rule cannot tell from contention (an
  occurrence's job-type copy out of step with its schedule, which no transition leaves) stays
  uncounted, bounded by the data like any pass-over.
  Contention is not counted (a skipping read that finds nothing, the waiting read, a candidate a peer
  claimed or that no longer qualifies), nor are settles (exhausted, finished, put back): the data bounds
  them, since each examined candidate is left out of the claim's later reads, a put-back one at most
  once, and there is one waiting read per domain and one round of domains. Counted this way, a shared
  claim no longer runs out of tries on small domains being emptied: the second version of this design
  counted the waiting read and its pass-over, and shared claims at 16 and 32 coordinators returned no
  job while about 2,000 occurrences were unclaimed. No time limit on a claim (user decision).
  `ClaimCandidates` keeps its other role, the size of a window of domains.
- **Limits on misfire skips** (user decision). A late SKIP head is cheap to dispose of, but a worker
  outage longer than the misfire threshold leaves one in front of every SKIP schedule of a domain, and
  one claim would dispose of all of them before returning. `ExecutionCoordinatorOptions`
  `MaximumMisfireSkipsPerSchedule` (5) and `MaximumMisfireSkipsPerClaim` (15, for dedicated and shared
  claims alike), set on the coordinator host and at least 1, bound the SKIPPED runs one claim inserts,
  whatever misfire handling produced them. When `ClaimRules.Decide` returns Skip and either limit is
  reached, the unit writes nothing, the occurrence stays for a later claim, and the domain's turn ends:
  a shared claim moves on to its next domain (where a job can still be claimed, and a further Skip ends
  that domain's turn too), a dedicated claim answers no job. The budget is the coordinator's, not a
  rule: `ClaimRules` is unchanged.
- **The bound.** A claim returns no job while claimable work remains only when, in every domain it
  tried, every remaining schedule with work was held by another unit at its last skipping read, after
  its one wait in that domain (the schedules held by the other N − 1 claimers and by any report or
  management write in progress, each of which commits without waiting on the claim); or when a SKIP
  limit or `ClaimCandidates` ended it. A remote worker whose HTTP request times out while its claim
  waits may leave a claimed occurrence it never received; its next claim re-takes it (its own held
  work comes first), using one more of the occurrence's attempts. Accepted: the wait lasts units, not
  polls. The README and
  the host and workers skills keep the consequence: an occurrence can start about one worker
  `PollInterval` late, so a schedule's misfire threshold, and `SchedulerOptions.MinimumMisfireThreshold`,
  must stay larger than the workers' `PollInterval`.
- **Measurement** (the method of #14 and D33, with the harness kept in the repository,
  `benchmarking/Pug.Scheduling.ClaimMeasurement`): Postgres 17 in Testcontainers with the database
  clock, N coordinator instances claiming back to back, each claim as a worker number of its own,
  runs left active, median of 3 runs. At each empty claim made while claimable work remained, the
  harness records how many occurrences and schedules still had work and when in the run it came; it
  counts the coordinator's pass-overs, last-resort reads and claim errors (deadlocks separately) by
  their log entries. Workloads: `plain`, `excluded` and `ungranted` as in D33 (20 domains); `single`
  (one domain, 2,000 schedules with one due occurrence each, shared claims) and `single-dedicated` (the
  same through dedicated claims); `clustered` (one domain, 100 schedules allowing several instances, 20
  adjacent due occurrences each, the domain's `maximumInstances` 20). Each cell is `develop` 06f1f25 /
  #60's first version 3e6e3d1 / this design.

  | workload | N | claims/s | p95 ms | empty claims while work remained | most schedules with work at such a claim (bound N − 1) |
  |---|---|---|---|---|---|
  | `plain` | 1 | 109 / 107 / 104 | 10.3 / 10.6 / 10.8 | 0 / 0 / 0 | 0 / 0 / 0 (0) |
  | `plain` | 4 | 346 / 345 / 323 | 12.9 / 12.8 / 14.0 | 1 / 0 / 0 | 1 / 0 / 0 (3) |
  | `plain` | 8 | 456 / 457 / 432 | 21.2 / 21.1 / 21.7 | 2 / 1 / 0 | 2 / 1 / 0 (7) |
  | `plain` | 16 | 482 / 480 / 435 | 44.5 / 45.1 / 46.4 | 4 / 3 / 0 | 5 / 5 / 0 (15) |
  | `plain` | 32 | 449 / 455 / 407 | 109.4 / 110.6 / 116.6 | 12 / 14 / 0 | 7 / 9 / 0 (31) |
  | `excluded` | 16 | 465 / 467 / 431 | 45.9 / 45.4 / 49.1 | 3 / 4 / 0 | 3 / 4 / 0 (15) |
  | `excluded` | 32 | 433 / 440 / 391 | 121.8 / 112.2 / 122.2 | 10 / 8 / 0 | 3 / 6 / 0 (31) |
  | `ungranted` | 16 | 468 / 473 / 439 | 46.5 / 45.1 / 47.3 | 6 / 4 / 0 | 3 / 3 / 0 (15) |
  | `ungranted` | 32 | 446 / 443 / 395 | 112.0 / 115.5 / 125.7 | 12 / 9 / 0 | 10 / 5 / 0 (31) |
  | `single` | 1 | 109 / 108 / 100 | 10.3 / 10.3 / 11.9 | 0 / 0 / 0 | 0 / 0 / 0 (0) |
  | `single` | 16 | 493 / 478 / 472 | 42.0 / 45.1 / 43.5 | 9 / 3 / 0 | 4 / 4 / 0 (15) |
  | `single` | 32 | 473 / 475 / 452 | 103.5 / 102.4 / 109.1 | 5 / 16 / 0 | 8 / 9 / 0 (31) |
  | `single-dedicated` | 1 | 232 / 230 / 212 | 5.2 / 5.3 / 5.5 | 0 / 0 / 0 | 0 / 0 / 0 (0) |
  | `single-dedicated` | 16 | 1026 / 1027 / 940 | 20.8 / 20.6 / 23.1 | 7 / 6 / 0 | 5 / 8 / 0 (15) |
  | `single-dedicated` | 32 | 925 / 926 / 845 | 57.1 / 55.5 / 62.9 | 32 / 29 / 0 | 13 / 9 / 0 (31) |
  | `clustered` | 4 | 252 / 295 / 306 | 29.7 / 17.3 / 14.5 | 18 / 6 / 1 | 79 / 1 / 1 (3) |
  | `clustered` | 8 | 189 / 329 / 393 | 71.3 / 35.7 / 24.7 | 222 / 27 / 6 | 100 / 3 / 3 (7) |
  | `clustered` | 16 | 132 / 296 / 390 | 139.2 / 88.8 / 58.3 | 815 / 65 / 17 | 100 / 4 / 9 (15) |
  | `clustered` | 32 | 101 / 241 / 318 | 294.4 / 239.6 / 190.9 | 1,456 / 114 / 22 | 100 / 59 / 15 (31) |

  The rows left out (`excluded` and `ungranted` at 1, 4 and 8; `single` and `single-dedicated` at 4 and
  8; `clustered` at 1) show the same pattern; the full tables are in pull request #60. With this design
  no claim in `plain`, `excluded`, `ungranted`, `single` or `single-dedicated` returned no job while
  work remained, and in `clustered` such claims came after 93 % of each run with at most N − 1 schedules
  with work. No claim failed and no deadlock occurred in any run. The cost is throughput where nothing
  contends: 4 to 11 % below `develop` (the join and the second row lock in every candidate read, and one
  waiting read per claimer at the end of a domain); `clustered`, where one schedule's occurrences
  contend, gained 1.2 to 3.1 times. #14 measured 429 to 764 failed "no longer qualifies" checks per 200
  claims; here they were at most 76 per run of about 2,000 claims, all at the moments a peer's claim
  committed between a read's start and its lock.
- **Tests** (both providers): a claim gets due work beyond more taken occurrences than it may examine
  (`AClaimGetsDueWorkBeyondMoreOccurrencesThanItMayExamineThatPeersClaimed`), beyond more held schedule
  rows (`AClaimPassesOverMoreHeldScheduleRowsThanItMayExamine`), and past a held schedule with more due
  occurrences than `ClaimCandidates` = 1, dedicated and shared
  (`ADedicatedClaimPassesOverAHeldScheduleWithMoreDueOccurrencesThanItMayExamine`,
  `ASharedClaimReachesTheNextDomainPastAHeldScheduleFillingTheFirst`); the last resort waits for a held
  schedule that is the domain's only work and then claims, or answers no job when the holder started it
  (`AClaimWaitsForAHeldScheduleThatIsTheDomainsOnlyDueWork`,
  `AClaimThatWaitedForAHeldScheduleAnswersNoJobWhenTheHolderStartedItsOccurrence`); the candidate reads
  skip or wait for a held schedule row (`TheCandidateReadsSkipOrWaitForAHeldScheduleRow`); contention
  costs no try and failures do
  (`AClaimPassesOverMoreRejectedCandidatesThanClaimCandidatesAndClaimsTheNext`,
  `ClaimCandidatesFailuresEndTheClaimBeforeALaterGoodCandidate`,
  `InconsistentCandidatesUseTriesAndEndTheClaim`); the SKIP limits, dedicated, per
  schedule and shared (`ADedicatedClaimStopsAtItsMisfireSkipLimitAndTheNextClaimGoesOn`,
  `AClaimStopsAtTheMisfireSkipLimitOfOneSchedule`, `ASharedClaimMovesOnFromADomainAtTheSkipLimit`), and
  their validation; and a stress test of claims, renewals, reports, releases and management actions on
  shared schedules that fails on any exception or deadlock
  (`ConcurrentTransitionsOnSharedSchedulesNeitherFailNorLeaveThemInconsistent`). On SQLite nothing is
  skipped and nothing waits for a row: a write unit holds the database's write lock, so a domain that
  comes up empty costs a second, redundant write unit for its waiting read. Accepted: it is cheap, and
  the coordinator does not know the provider.

## D35 — The abstractions split by audience

`Pug.Scheduling.Abstractions` held three audiences' contracts: the scheduler host's (`IScheduler`,
`ISchedulingAdministration`, retention, options), the coordinator's, which workers call, and worker
management's. Every worker project referenced all of it. Following D28's rule that a worker host
references nothing it does not need, the contracts are split (user decisions):

| Project | Types | Namespace |
|---|---|---|
| `Pug.Scheduling.Common` | `SecurityObjectTypes`, `TimerBounds`, `RunResults`: shared by every side | `Pug.Scheduling` |
| `Pug.Scheduling.ExecutionCoordinator.Abstractions` | `IExecutionCoordinator`, `ClaimNotHeldException`, `UnknownRunException`, `CoordinatorSecurityOperations` | `Pug.Scheduling` |
| `Pug.Scheduling.Worker.Abstractions` | `IScheduleWorker`, `IScheduleWorkerRegistry`, `WorkerSecurityOperations`, `WorkerFaults` | `Pug.Scheduling.Worker` |
| `Pug.Scheduling.ExecutionCoordinator.Models` | `ClaimedJob`, `ScheduledJobContext`, `JobOutcome` | `Pug.Scheduling.Models` |
| `Pug.Scheduling.Worker.Models` | `WorkerInfo` | `Pug.Scheduling.Models` |
| `Pug.Scheduling.Abstractions` | the rest: the scheduler host's contracts | `Pug.Scheduling.Abstractions` |

- **Namespaces.** The coordinator's contract is in `Pug.Scheduling`, not
  `Pug.Scheduling.ExecutionCoordinator`: a namespace of that name would clash with the
  `Pug.Scheduling.ExecutionCoordinator` class wherever both are seen (CS0434). Code anywhere under
  `Pug.Scheduling` resolves the `Pug.Scheduling` types without a `using`.
- **References.** The three new projects are contracts (`net6.0;net8.0;net10.0`). Common references
  nothing; the coordinator and worker contracts reference Models and Common, as does
  `Pug.Scheduling.Abstractions`. `Pug.Scheduling.Worker` references the coordinator, worker and job
  handler contracts and no longer `Pug.Scheduling.Abstractions`; `Pug.Scheduling.Worker.WebApi`
  references only the worker contracts (and `WebApi.Models`). `Pug.Scheduling` and
  `Pug.Scheduling.WebApi` serve both surfaces and reference both.
- **The clients split the same way** (user decision). `ExecutionCoordinatorClient` moves into
  `Pug.Scheduling.ExecutionCoordinator.Client` (namespace `Pug.Scheduling.Client`, unchanged, for the same
  clash as above), which references the coordinator contract and `WebApi.Models` only;
  `Pug.Scheduling.Client` keeps `SchedulerClient` and `SchedulingAdministrationClient` and no longer
  references the coordinator contract. The failure translation both share, `ApiFailures`, now depends
  on neither surface (the run-now 409 mapping moved into `SchedulerClient`, its only caller) and is
  compiled into the coordinator client as a linked source file, as `Pug.Scheduling.Worker.WebApi` does
  with `ApiAccess.cs`. A remote worker host (`Pug.Scheduling.Worker.DependencyInjection` and
  `Pug.Scheduling.ExecutionCoordinator.Client`) therefore receives none of the scheduler's contracts.
- **The worker types are renamed `ScheduleWorker`** (user decision): `IScheduleWorker`,
  `IScheduleWorkerRegistry`, `ScheduleWorker`, `ScheduleWorkerRegistry`, `ScheduleWorkerEndpoints`
  (`MapScheduleWorkerEndpoints()`, endpoint names `GetScheduleWorkers`, `GetScheduleWorkerInfo`,
  `PauseScheduleWorker`, `ResumeScheduleWorker`), `ScheduleWorkerEndpointOptions`,
  `ScheduleWorkerRegistrations` and `ScheduleWorkerGroup`, and the security object type
  `SecurityObjectTypes.ScheduleWorker` with the value `SCHEDULE_WORKER`. Grants stored under
  `SCHEDULER_WORKER` must be granted again under the new value. The decisions above this one keep the
  old names, as they were written.
- **String constants** (user decision): of the string-constant classes in Models, only `RunResults` is
  shared across packages, by the worker (which reports `SUCCEEDED`, `FAILED`, `TIMED_OUT`) and by the
  scheduler and coordinator (which write `SKIPPED` and `ABORTED`), so it moves to Common.
  `WorkerFaults`, used by the worker alone for `WorkerInfo.Fault`, moves to the worker contracts.
  `OccurrenceStatuses`, `RunTriggers` and `MisfireHandlings` stay in Models: only the scheduler side
  (with retention and the store's SQL) uses them.
- **Models beside their contracts** (user decision): `ClaimedJob` moves to
  `Pug.Scheduling.ExecutionCoordinator.Models` (referenced by the coordinator contract; it references
  Models for `ScheduledJobContext`) and `WorkerInfo` to `Pug.Scheduling.Worker.Models` (referenced by the
  worker contracts, which no longer reference Models; it references nothing). Both keep the namespace
  `Pug.Scheduling.Models`, so no code changed but the project references.
- **The run and its outcome** (user decision): `JobOutcome` moves to
  `Pug.Scheduling.ExecutionCoordinator.Models` too, and `ScheduledJobContext` with it, since Models'
  `ScheduleRun.Outcome` and `OccurrenceInfo.LastOutcome` embed `JobOutcome`, and the coordinator's
  models referencing Models (for `ClaimedJob.Context`) would otherwise make a cycle. The coordinator's
  models now reference only `Pug.Effable`; Models references them. The coordinator contract and the job
  handler contract reference them and not Models, so `Pug.Scheduling.Worker` and a handler library no
  longer receive Models.
- **The Web API models split the same way** (user decision), all keeping the namespace
  `Pug.Scheduling.WebApi.Models`: `Pug.Scheduling.WebApi.Common` (`ApiBasePaths`, `BadRequestResultInfo`:
  every surface's; references nothing), `Pug.Scheduling.ExecutionCoordinator.WebApi.Models`
  (`JobRunClaimRequest`, `JobRunCompletion`; references the coordinator's models and WebApi.Common) and
  `Pug.Scheduling.WebApi.Models` (the scheduler's and administration's; references Models and
  WebApi.Common). The coordinator client references the coordinator's Web API models, and
  `Pug.Scheduling.Worker.WebApi` only WebApi.Common. A remote worker host
  (`Pug.Scheduling.Worker.DependencyInjection` and `Pug.Scheduling.ExecutionCoordinator.Client`) now
  receives no scheduler package at all: neither `Pug.Scheduling.Abstractions` nor Models nor the
  scheduler's Web API models.

## D36 — Distributing the schema (#66)

Before the first NuGet release, the schedule store's schema becomes something a host can apply in one
call, that cannot change once released, and that a host can check at start-up. Until then, each
provider's `DapperData` declared its scripts as C# strings; hosts applied them with a DbUp snippet
copied from the `scheduling-host` skill, where `RunGroupOrder` was easy to get wrong; nothing stopped a
released script from being edited; and a host that forgot to migrate failed at its first query. How to
write, release and apply steps: `docs/schema-steps.md`.

- **Releases, plans and steps (user decision: the model of the Sqetch migration tool, used as it is
  intended).** A release is named after the package version that ships it and is assigned only when
  that version is released (user decision). A plan groups the steps of one issue or task and may
  require earlier plans. A step has deploy, verify and rollback SQL. A step's identity, `plan/step`,
  never names a release, so the entry a migration tool's journal keeps for it never changes when its
  plan is released. Each release closes with a marker step the manifest generates,
  `<release>/schema-release`, which writes the release's name into the new `schedulingSchema` table
  (one row, identifier 1); the database's release is read from there, however it was migrated. The
  marker is guarded (review of PR #68): a later release's deploy updates the row only `where release =
  '<previous>'`, so its verify fails on a database at any other release; the first release's insert is
  refused by the primary key when a row exists; each rollback changes the row only while it names the
  release rolled back.
- **Unreleased plans are allowed in branches (user decision).** A release build fails while any plan
  is unreleased: `dotnet test -p:SchemaRelease=true` turns on `SchemaReleaseTests`, which are skipped
  otherwise. The property reaches the tests as assembly metadata, so test binaries built in one mode
  must not be reused for the other. Packing guards the same rule (review of PR #68): `dotnet pack
  -p:SchemaRelease=true` of a provider fails while it embeds a step its `Schema/schema.lock` does not
  list (`src/SchemaReleaseGuard.targets`, an MSBuild target that reads the resources and the lock as
  files; loading the built assembly to read the manifest was rejected as fragile).
- **A C# manifest decides the order and the names (user decision),** not the file names: each
  provider's `ScheduleStoreSchema.Manifest`, a lazily built static (`ApplicationData` calls
  `InitializeUpgradeScripts()` from its constructor), holding the design comments that the C# strings
  held before. The SQL is in embedded resources, `Schema/<plan>/<step>.{deploy,verify,rollback}.sql`.
  `GetSchemaUpgradeScripts()` keeps its signature and is built from the manifest
  (`SchemaManifest.ToSchemaVersions()`: one schema version per release, and one more for the
  unreleased plans).
- **The DDL stays provider-specific (user decision):** each provider keeps its own SQL files and its
  own manifest, with the same plan and step names on both. Only the loader types are shared:
  `SchemaStep`, `SchemaPlan`, `SchemaRelease`, `SchemaManifest`, `ISchemaReleaseMarker` (each
  provider's marker SQL) and the internal `SchemaLock`. They live in a project of their own,
  `Pug.Scheduling.Data.Schema` (moved out of `Pug.Scheduling.Data.Dapper` during the work), which
  references only `Pug.Application.Data.Models`: none of them uses Dapper, and the migration adapters
  need them without the session base.
- **The freeze is a hash lock with a test (user decision).** Each provider's `Schema/schema.lock`
  lists every released step, the marker steps included, with the SHA-256 of its deploy, verify and
  rollback SQL (line endings normalized to LF; `.gitattributes` keeps `*.sql` and `*.lock` at LF).
  `SchemaLockTests` fails when a released step changed, disappeared or moved, when one is missing from
  the lock, or when the lock holds a release the manifest does not list, and prints the lines to
  append for a release assigned but not yet locked. Before the first release the locks hold only their
  header.
- **A step's script is its deploy followed by its verify (user decision),** `SchemaStep.Script`: one
  script in one transaction, so a verify that fails rolls the whole step back, as Sqetch's verify
  phase would. DbUp, `GetSchemaUpgradeScripts()` and the file for database administrators all apply
  it.
- **Version 1 is cleaned up before the freeze (user decision).** The scripts of the collapsed version
  1 (D30, D32, D33) become the unreleased plans `schedule-store` (steps `schedule-table`,
  `occurrence-table`, `run-table`, `domain-settings-table`), `domain-exclusions` (requires
  `schedule-store`; step `domain-exclusion-table`) and `schema-release` (step
  `schema-release-table`). The #54 script's create-then-drop of `ixOccurrenceOldestDue` is folded away:
  the index is never created. Every step got verify SQL and a reviewed rollback (each drops the table
  its deploy created). A pre-release database must be dropped and recreated, as under D30.
- **On SQLite a verify is one statement, and a deploy returns no rows** (found in sub-phase A).
  Microsoft.Data.Sqlite's `ExecuteNonQuery`, which DbUp calls, stops at the first statement that
  returns columns and runs the statements after it while disposing its reader, discarding their
  errors: a second check in a verify would never fail. A SQLite verify therefore joins its checks with
  `union all` in one statement: the columns `where 0`, each index with `indexed by` in a query that
  repeats a partial index's predicate word for word (partial indexes plan this way), and values through
  `json()`, which fails with "malformed JSON" on a message. Postgres verifies use `where false`,
  `::regclass` casts and `do $$ … raise exception … $$`. No step holds a `$word$` token (a DbUp
  variable), a statement that starts or ends a transaction, a `returning` clause in a SQLite deploy, or,
  on SQLite, a line holding only `;` (where DbUp's SQLite connection manager splits a script). A verify
  may be blank where no cheap check exists; on SQLite one that is not blank is one statement.
  `SchemaManifestTests` checks all of these rules on each provider's manifest and on a manifest
  releasing today's plans with the provider's real marker, so the generated marker steps are covered
  before the first release.
- **The DbUp adapters (user decision; issue #66's scope):** `Pug.Scheduling.Data.Postgres.DbUp` and
  `Pug.Scheduling.Data.SQLite.DbUp`, separate packages so the core providers take no DbUp dependency.
  `DbUpSchemaMigration.MigrateSchedulingSchema( connectionString, logger, options )` applies the
  manifest's steps the journal lacks, unreleased plans included, with `WithTransactionPerScript()` (each
  step and its journal row in one transaction) and `WithVariablesDisabled()`, each step under its
  identity with `RunGroupOrder` from its position; it returns the identities applied and throws an
  `InvalidOperationException` naming the failed step.
  - On Postgres a non-pooled connection holds `pg_advisory_lock` with a fixed key (`"PugSched"` read as
    a 64-bit integer) around the upgrade, because DbUp takes no lock and several hosts may start at
    once. The migration must connect directly or through a pooler in session mode: a pooler in
    transaction or statement mode runs the lock and the unlock on different server connections. The
    unlock's answer is read, and an unlock that finds the lock not held throws an
    `InvalidOperationException` naming that cause, even after an upgrade that succeeded, whose steps
    stay applied and journaled (user decision, review of PR #68): a migration that was not serialized is
    refused as unsafe. A failed upgrade is reported first, with the lock problem added to its message. The journal,
    `schedulingschemajournal`, is lower case (DbUp quotes the name) and lives in the connection's current
    schema, `current_schema()`, read on the lock's connection and passed to DbUp as the journal's schema
    (review of PR #68; an unqualified journal was found by DbUp's `to_regclass` through the whole
    `search_path`, so a store in `b` with `Search Path=b,public` read another store's journal in `public`
    and applied nothing). No existing schema on the path fails the migration before it applies anything.
    The upgrader is built with a null schema: given only the connection string, DbUp would take its
    `Search Path` as the name of a schema to create (the whole list, commas included).
  - **Time limits (review of PR #68):** `DbUpSchemaMigrationOptions`, one type per adapter in the
    adapter's package (the limits are the adapter's: `Pug.Scheduling.Data.Schema` knows no migration
    tool, and the Postgres limits mean nothing on SQLite). Each is null by default, which keeps the
    behaviour without it. Postgres: `CommandTimeout` (DbUp's execution timeout per statement),
    `LockTimeout` (`set local lock_timeout`, prepended to each step as it is handed to DbUp, so the
    step's SQL and its locked hashes do not change) and `AdvisoryLockTimeout` (`lock_timeout` on the
    lock's own session, which bounds the advisory-lock wait without polling; a timeout throws and applies
    nothing). SQLite: `CommandTimeout`, applied as the migration's connections' Default Timeout, since
    Microsoft.Data.Sqlite bounds the `BEGIN IMMEDIATE` of each step by it, not by a command's timeout.
  - On SQLite the journal is `schedulingSchemaJournal`, the migration takes no lock (a SQLite store
    belongs to one host), and it sets WAL mode afterwards (user decision); an in-memory database cannot
    be in WAL mode, which is logged as a warning.
- **One migration tool per database, for its whole life (user decision):** DbUp now, Sqetch in #67, or
  the file for database administrators. A tool that did not migrate a database from the start finds no
  record of the applied steps and would run them again; switching tools is not supported.
- **The `SchemaUpgradeScript.Sequence` defect is not relied on.** `Pug.Application.Data` reports it as 0
  for every script (NDWX/Pug.Application.Data#1). The adapters order the steps by their position in
  `SchemaManifest.Steps`, and `GetSchemaUpgradeScripts()` lists them in that order.
- **The file for database administrators (user decision: `Render()` and its test only).**
  `SchemaManifest.Render( afterRelease )` writes the steps of the releases after `afterRelease` (every
  release when it is null), each between `begin;` and `commit;`, under a header naming the release the
  database must hold. Before the first step, the marker's precondition (`ISchemaReleaseMarker.
  Precondition`; review of PR #68) raises an error unless the database is at `afterRelease`, or records
  no release for a new database, so a file run on the wrong database stops before any step commits. It
  holds released steps only. It is run with `psql -v ON_ERROR_STOP=1` or the
  `sqlite3` shell with `.bail on`, never through `ExecuteNonQuery`; such a database is migrated by hand
  for its whole life. Attaching the files to GitHub releases is left to the continuous integration and
  NuGet work (done in #69: each release attaches them, D37).
- **The start-up check is opt-in (user decisions, revising sub-phase D).** It compares the release
  that the provider package needs (the last of its manifest's releases) with the release the database
  records, and fails the host's start when the database is behind, ahead or cannot be read. Ahead fails
  too (user decision): strict, so a host older than the database's schema never starts against it. It
  is a hosting sanity check, not a business rule. Sub-phase D placed it in `Pug.Scheduling.Services`,
  registered by `AddScheduling`, reading two new `IDataSession` members. Since it only makes sense for a
  host that uses the schema this library provides, it moved:
  - into a new package, `Pug.Scheduling.Data.Dapper.SchemaValidation`, beside the Dapper stores it
    checks: `SchemaReleaseCheckService` (an `IHostedLifecycleService` that checks in `StartingAsync`,
    which the host runs before any hosted service's `StartAsync`, so no worker, retention sweep or web
    server starts), the pure rule `SchemaReleaseRules.Compare` (current, behind or ahead, by position in
    the manifest's list of releases), and `AddScheduleStoreSchemaValidation()`, which registers it once.
    `AddScheduling` registers no check, and `Pug.Scheduling.Services` holds the retention sweep only;
  - off `IDataSession`: `IScheduleStoreSchemaSession` (`SchemaReleases`, `GetSchemaReleaseAsync()`) is
    in `Pug.Scheduling.Data.Dapper` and implemented by `DapperDataSessionBase`, so a store of the host's
    own implements nothing extra. `GetSchemaReleaseAsync()` reads the catalog first (the
    `TableExistsQuery` dialect hook: `to_regclass` on Postgres, `sqlite_master` on SQLite), so a missing
    table reads as no release. The release list sits on the session, although it is a constant of the
    package, because the check reaches the store only through `IApplicationData<IDataSession>` and so
    needs no reference to a provider; each provider's `DapperData` passes it through an internal session
    constructor, and the providers' public `DapperDataSession( IDbConnection )` constructors keep their
    signature from before #66, taking the list from the manifest. A failure to read the release names
    its likely cause: reachability for `UnableToConnect` or a transient `DbException`, the user's grants
    and the schema otherwise. A store whose
    sessions do not implement the interface fails the start with a message saying so.

  Before the package's first release there is nothing to check a database against: a database that
  records no release passes (a database never migrated then fails at its first query, as before), and
  one that records any release is ahead.
- **Tests (user decision on Moq):** Moq may also stand in for an `IDataSession` whose members are never
  called, as `SchedulingRegistrationTests` does for a store without the schema. The test fixtures and
  the measurement harness migrate through the adapters; the hand-written DbUp helpers are gone.
- **After the first release:** a released step never changes, and a fix is a corrective plan in a
  later release. D30's rule of editing version 1 ends. A schema change bumps at least the provider
  package's minor version; a change the old code cannot run against bumps the major version. The
  deployment order for such a change is: stop every old host, migrate, start the new hosts. With the
  start-up check enabled, every schema release needs that order, an additive change included: once the
  database is migrated it is ahead of the old hosts, which then do not restart.

## D37 — Versioning and the release pipeline (#69)

Before the first release (0.1.0), the packages get one source of metadata, a version scheme for 0.x and
for 1.0, continuous integration and a release pipeline. How to release: `RELEASING.md`.

- **Before 1.0: one version (user decision).** Every package ships at one shared 0.x version, `<Version>`
  in the root `Directory.Build.props`, which also holds the metadata every package shares (authors,
  repository, licence, the root `README.md` as each package's readme, symbol packages and Source Link).
  Version 0.x promises no compatibility and the contracts still change with most issues, so separate
  version lines would only add bookkeeping.
- **Exact versions between the packages (user decision).** Each package depends on the other
  Pug.Scheduling packages at exactly its own version (`[0.1.0]`), so a host cannot restore packages of
  two 0.x releases side by side: a mismatch fails at package restore instead of at run time. `dotnet pack`
  writes a minimum version (`>=`) for a project reference, so the root `Directory.Build.targets` rewrites
  the versions NuGet's pack targets collect and fails the pack if that rewrite stops applying (it relies
  on NuGet's internal target and item names).
- **From 1.0: three version lines sharing the major version (user decision).**
  - **Contracts:** `Common`, `Models`, `ExecutionCoordinator.Models`, `Worker.Models`, `Abstractions`,
    `ExecutionCoordinator.Abstractions`, `Worker.Abstractions`, `JobHandler.Abstractions`,
    `WebApi.Common`, `WebApi.Models` and `ExecutionCoordinator.WebApi.Models`, versioned independently
    under strict semantic versioning.
  - **Server:** `Pug.Scheduling`, `Services`, `DependencyInjection`, `WebApi`, `Data.Abstractions`,
    `Data.Dapper`, `Data.Schema`, `Data.Postgres`, `Data.SQLite`, both DbUp adapters and
    `Data.Dapper.SchemaValidation`, moving together as one version, after which a schema release is
    named. `Data.Abstractions` belongs here despite its name: `IDataSession` gains members with most
    features, and a provider built against an earlier `IDataSession`, loaded beside a later
    `Pug.Scheduling`, fails to load at run time. The server line's packages therefore keep exact versions
    between them, and depend on the contracts at a minimum version, which lets the contracts move on
    their own.
  - **Worker and client:** `Worker`, `Worker.DependencyInjection`, `Worker.WebApi`, `Client` and
    `ExecutionCoordinator.Client`, which depend only on the contracts, so a remote worker host need not
    upgrade when the server line ships a fix.
- **The contracts' rule within a major version (user decision).** Most contract interfaces are
  implemented in two lines (`IScheduler` and `ISchedulingAdministration` by the facades and by the
  clients, `IExecutionCoordinator` by `ExecutionCoordinator` and `ExecutionCoordinatorClient`), and hosts
  implement `IScheduledJobHandler`. Within a major version, new types, new optional model properties and
  new constants may be added; an existing interface never gains a member (a new capability is a new
  interface, or waits for the next major version); and the coordinator's routes keep accepting the
  requests of every earlier worker and client release of the major version, so request fields are only
  ever added as optional. From 1.0, .NET package validation (`EnablePackageValidation`, with the line's
  last release as its baseline) enforces this at pack time. The split, its props files and tag prefixes,
  the contracts' references relaxed to a minimum version and the validation baselines are made at 1.0,
  in an issue of their own.
- **Tag per product (user decision; the pattern of Pug.Sal and Pug.Sqetch).** During 0.x the tag
  `scheduling-v<X.Y.Z>` releases every package at `X.Y.Z`, and `scheduling-pre-v<X.Y.Z>` makes the
  pre-release `X.Y.Z-pre.<UTC stamp>`; the tag's `X.Y.Z` must equal `<Version>`. A manual run of the
  release workflow is a dry run that tests and packs `<Version>-dev.<stamp>` (or `<Version>` itself when
  asked to build as a release, below) and publishes nothing. From
  1.0 each line gets a prefix of its own (`scheduling_contracts-v`, `scheduling_server-v`,
  `scheduling_worker-v`, the underscore keeping the `scheduling-*` patterns from matching them), with
  each line's version in a props file of its own.
- **Tags on `main` (user decision).** Release and pre-release tags go on `main`, after `develop` is merged
  into it; the release workflow's first job fails for a tagged commit that is not on `origin/main`. It
  also fails, before anything is built, for a tag whose version differs from `<Version>`, while the
  publishing variable `NUGET_USER` is unset, for a release version already on nuget.org from another
  commit (a moved tag), for a pre-release of an `X.Y.Z` already released, for a pre-release tag whose
  commit already has a pre-release of `X.Y.Z` on nuget.org (read from the probe package's nuspec), and for
  a tag whose GitHub release is already published (review of PR #70). A pre-release tag may be moved
  while its GitHub release is a draft, and is refused once that release is published (user decision): the
  run would otherwise push packages to nuget.org, which cannot be undone, and fail only at the release.
  A failed run is finished with "Re-run failed jobs"; "Re-run all jobs" decides the version and builds
  again, which the pre-release check above refuses and which, for a release tag, would mix two builds of
  one commit (documented in `RELEASING.md`, not refused, since a version on nuget.org from the same commit
  is also what a legitimate re-run of failed jobs leaves).
- **Built once, the stronger guarantee (user decision).** A release publishes the packages its own tested
  build packed, never a rebuild (borrowed from Pug.Application.Security), and those packages hold the very
  assemblies the tests ran: `build/build.ps1`'s test stage builds at the full version being packed, and
  its pack stage packs that build with `dotnet pack --no-build`. The test stage records the version, the
  release-build switch and the commit it built in `artifacts/build.json` once the tests pass; the pack
  stage fails before packing when its arguments or the commit differ from the record, and after packing
  unless every packed assembly carries the recorded version and commit in its informational version. Test
  and pack run in one job (`.github/workflows/build.yml`, a reusable workflow that `ci.yml` and
  `release.yml` both call, so continuous integration and releases run one procedure), and the publishing
  jobs download its artifact. Every step lives in `build/build.ps1`, so each one runs locally too.
  Uncommitted changes in the working tree fail the test stage on GitHub Actions and only warn locally,
  recorded in the build record, so a change can still be tried before it is committed (review of PR #70).
- **Previews from `develop` (user decision).** Every push to `develop` publishes its packages to GitHub
  Packages as `<Version>-preview.<run number>`, so a consuming application can try a change before it is
  released; other branches build `<Version>-dev.<stamp>`. A preview of an `X.Y.Z` already released on
  nuget.org is not pushed (it would sort before the release), with a warning to bump `<Version>`.
- **Publishing.** nuget.org through trusted publishing (`NuGet/login`, the `NUGET_USER` repository
  variable), in a `release` GitHub environment; then a draft GitHub release holding the packages, the SQL
  files of a release and `SHA256SUMS`, which the owner publishes by hand. A trusted publishing policy
  matches the repository, the workflow file and the environment, not the ref, and an environment that a
  job creates on first use has no protection, so the environment's protection is the gate (review of
  PR #70): it is created, before the first tag, with required reviewers and a deployment rule admitting
  only tags matching `scheduling-v*` and `scheduling-pre-v*`, and a tag ruleset restricting those tags
  to the owner is recommended (`RELEASING.md`, One-time setup). The push stage takes only `X.Y.Z` and
  `X.Y.Z-pre.<stamp>` on nuget.org and fails there for a pre-release of a released `X.Y.Z`, rather than
  skipping it as it does for the previews on GitHub Packages, so a draft never claims packages that were
  not pushed; the release stage checks that `dist/` holds packages at the version the tag builds.
  The `pug-scheduling` Claude Code plugin is versioned with the packages: `build/build.ps1` fails when
  its `plugin.json` version differs from `<Version>`.
- **The schema in a release.** A release tag builds, tests and packs with `-p:SchemaRelease=true`: the
  tests refuse unreleased plans (D36), the provider packs refuse a step missing from their lock (D36), and
  a new test refuses a newest schema release named after a version newer than the packages' `X.Y.Z`, which
  catches a mistyped release name (compared numerically, ignoring pre-release labels; the comparison is
  unit-tested on every run, the assertion runs in the release build only and reads each provider
  assembly's informational version). The release then attaches, per provider, the file for a new database
  (`Render( null )`) and one upgrade file from each earlier schema release (`Render( release )`), written
  by `build/Pug.Scheduling.SchemaFiles`, a console project in the solution that is never packed, from the
  tested build. A pre-release tag and a dry run build without the switch: unreleased plans are allowed in
  a pre-release, which ships no SQL file. A dry run can opt in (the workflow's `schema-release` input), so
  a release commit merged into `main` can be checked before it is tagged; it then builds `<Version>`
  itself, as the tag will, so that a pack warning only a stable version raises (NU5104) shows before the
  tag (review of PR #70). Schema release names must ascend in semantic versioning's precedence, which the
  manifest's validation checks in every build (review of PR #70): a release named `0.1.5` after `0.2.0`
  is a mistyped name that the version guard alone would let through.

## Verification conventions

Completion gate: `dotnet build Pug.Scheduling.slnx -warnaserror -m:1` clean **and**
`dotnet test tests/Pug.Scheduling.Tests` green. The store-backed suites (coordinator,
scheduler, worker groups, migration) are generic over fixture interfaces and run against both
providers: SQLite (a temporary database per fixture, migrated by the SQLite DbUp adapter,
`MigrateSchedulingSchema`, which sets WAL mode; the busy timeout in the connection string) and
PostgreSQL via Testcontainers (one `postgres:17-alpine` container per test run, a database per
fixture migrated by the Postgres DbUp adapter; D36). The Postgres classes carry `[Trait( "Category", "Postgres" )]`
and need Docker (on this machine: `sg docker -c "dotnet test tests/Pug.Scheduling.Tests"`); without
Docker run `--filter "Category!=Postgres"`. The HTTP/API suites stay on SQLite.

## Phase status (per approved plan; pause for user review after every sub-phase)

- **1a Models + Abstractions — DONE**  · **1b Data.Abstractions — DONE** · **1c Leases — DONE**
  · **1d implementation (core/data/worker/DI + 44 tests) — DONE**
  · **1e WebApi (schedule, execution coordinator and worker endpoints, 29 endpoint tests; 75
  total) — DONE**
  · **1f `.Client` (both facades), packaging metadata, README — DONE (88 tests)**
- **Execution rework** (plan: single-job workers, no dispatcher, worker groups):
  **A coordinator contract (`claimant` + `worker`, one job per claim, job-type filter, candidate
  window, schema v2 index) and coordinator logging — DONE (107 tests)**; **B job-handler projects /
  factory registry / no dispatcher (D19, 123 tests) — DONE**; **C worker groups, host-wide
  numbering, per-worker management (D20, 154 tests) — DONE**.
- **Postgres test coverage (#3)** — store-backed suites on both providers, Postgres via
  Testcontainers, plus a many-coordinators claim race; lease arbitration fixed to READ COMMITTED
  (D21) — **DONE (210 tests: 155 SQLite/other, 55 Postgres)**.
- **Schedule-store isolation (#5)** — coordinator and scheduler units READ COMMITTED, conditional
  adoption, finished-occurrence guard on claim; late-completion-vs-adoption and
  management-vs-completion race tests on both providers (D22) — **DONE (214 tests: 157
  SQLite/other, 57 Postgres)**.
- **Coordinator redesign (#10)** — lease on the schedule row, lock-decide-write transitions, atomic
  SQLite units, handler detach (D23, D24, D25). **A** shared Dapper session, `UnitsOfWork`, SQLite
  enlistment, `TimeProvider`; **B** schema v3, state machine, run-now refusal, Leases removed;
  **C** interval grid and per-policy baselines; **D** worker detach, `TimerBounds`; **E** documentation
  reconciliation — **DONE (310 tests)**, awaiting the user's single review (no pause between
  sub-phases, by user decision, for this work only). Closes #7, #8, #9. Follow-ups: **#11**
  (`AbandonClaimAsync`: graceful shutdown releases the lease; **DONE**, D27), **#12** (database-clock lease expiry: `ISchedulingClock`, `DatabaseClock` by default; **DONE**, D23),
  **#13** (shared SQLite enlistment package), **#14** (`for update skip locked` on Postgres claims;
  **implemented**, D23 amendment, awaiting review).
- **Worker claim lifecycle (#35)** — `ClaimedJob.ClaimDuration`, the worker's own lease deadline,
  failure classification, refusals retried (never a self-pause; `CLAIM_REFUSED` and
  `RefusedPollRetryInterval` for refused claims), a report window bounded by the lease alone,
  unrecorded successes replayed (`UnrecordedSuccesses`), and clients throwing on every failure status
  (D29) — **implemented, awaiting review**.
- **Occurrences stored as rows (#53, stage 1)** — the `occurrence` table, claim/report/run-now/definition
  update on occurrence rows, schema collapsed to version 1 (D30) — **implemented, awaiting review**.
  Stage 2 (pause/resume/disable/enable/soft delete) and stage 3 (instances, per-domain settings,
  retention) followed (D31, D32).
- **Management actions on occurrence rows (#53, stage 2)** — pause, resume (RUN_ALL insertion and
  count), enable, disable, soft delete, registration state, rule 3 and the PAUSING/CANCELLING report
  rows (D31) — **implemented, awaiting review**.
- **Several instances, per-domain settings and retention (#53, stage 3)** — `AllowMultipleInstances`
  and `OccurrenceRules.HoldsChain`, the instance limit and the chain's advance at a first claim, the
  `domainSettings` table with `ISchedulingAdministration` (facade, endpoints, client), the resume cap
  from the domain, opt-in retention of ended occurrences and deleted schedules (D32) — **implemented,
  awaiting review**. Issue #53 is complete once stages 1 to 3 are merged. Next: issue #54 (the domain
  rotation and exclusions; the exclusions got a table of their own rather than extending
  `domainSettings`, D33).
- **Claims partitioned by domain (#54)** — dedicated and shared claims, the rotation per job-type
  filter (`RotationRules`, own-held domains first), exclusions (`domainExclusion`, managed through
  `ISchedulingAdministration`, with `OldestDue`), coordinator grants qualified by domain, the domain on
  `WorkerOptions`, `WorkerInfo` and the claim route, and the measurement (D33) — **implemented,
  awaiting review**.
- **Claims that return no job while work is due (#26)** — one lock order (the claim's candidate reads
  lock the schedule), a waiting read as each domain's last resort, `ClaimCandidates` counting only
  failures and extra windows, limits on misfire skips per schedule and per claim, the bound stated and
  measured, the deterministic and stress tests on both providers, and the measurement harness extended
  (D34) — **implemented, awaiting review**.
- **The abstractions split by audience** — `Pug.Scheduling.Common`, `Pug.Scheduling.ExecutionCoordinator.Abstractions`
  and `Pug.Scheduling.Worker.Abstractions` out of `Pug.Scheduling.Abstractions`, and
  `Pug.Scheduling.ExecutionCoordinator.Client` out of `Pug.Scheduling.Client` (D35) — **implemented,
  awaiting review**.
- **Distributing the schema (#66)** — the schema as releases, plans and steps in embedded SQL with a
  C# manifest per provider (`Pug.Scheduling.Data.Schema`), the hash lock and the release-build check,
  the DbUp adapters (`MigrateSchedulingSchema`), the file for database administrators (`Render`), and
  the opt-in start-up check (`Pug.Scheduling.Data.Dapper.SchemaValidation`) (D36) — **implemented,
  awaiting review**.
- **Versioning and the release pipeline (#69)** — one source of package metadata with one 0.x version
  and exact versions between the packages (sub-phase A); the build script and continuous integration
  with previews from `develop` to GitHub Packages (sub-phase B); the release workflow on
  `scheduling-v` / `scheduling-pre-v` tags on `main`, the tested build packed once, nuget.org through
  trusted publishing, a draft GitHub release with the SQL files for database administrators, the schema
  release version guard, and `RELEASING.md` (sub-phase C) (D37) — **implemented, awaiting review**. Next:
  the first release (0.1.0), whose release commit follows `RELEASING.md`.
- **Phase 1 COMPLETE.** Carry-over: webhook dispatch (D14, superseded by D19: a webhook is now a
  handler) still deferred.
- **Phase 2** `Pug.ReportConfigurations` (sub-phases 2a–2e, same shape as this repo).
- **Phase 3** SaaS integration (handler + `IEmailSender`/MailKit + `IEmailSenderProvider`,
  recipient policy, output store, link-first delivery ≤ 5 MB attachments, owner impersonation at
  generation time — runs execute as the stored owner, never system).
- **Phase 4** hardening + Corea-style demo host.
