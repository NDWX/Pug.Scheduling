# Pug.Scheduling

Generic, tenant-aware, DB-backed job scheduling framework (part of the `Pug.*` family), built for
scheduled report generation in the user's SaaS but application-agnostic. Design rationale and
phase status live in `docs/DECISIONS.md` — **read it before making design changes**; every major
shape here was explicitly decided with the user.

## Build & test gate (completion gate — never declare done without it)

```sh
dotnet build Pug.Scheduling.slnx -warnaserror -m:1
dotnet test tests/Pug.Scheduling.Tests
```

The Postgres test classes (`[Trait( "Category", "Postgres" )]`) start a Testcontainers PostgreSQL
and need Docker — on this machine run the tests as `sg docker -c "dotnet test tests/Pug.Scheduling.Tests"`.
Without Docker, `--filter "Category!=Postgres"` runs the rest.

## Solution layout

| Project | Role |
|---|---|
| `Pug.Scheduling.Models` | `WorkerInfo { Claimant, Worker, JobType, Domain (null: a shared group), Paused, Fault, LastPoll, ActiveJobs, DetachedJobs }` (`Fault`: a `WorkerFaults` value — only `CLAIM_REFUSED`, while the coordinator refuses its claims; independent of `Paused`, clears by itself), `ClaimedJob { Context, Timeout, ClaimExpiry, ClaimDuration }` (`ClaimDuration` = the coordinator's `LeaseDuration`, at least `ExecutionCoordinatorOptions.MinimumLeaseDuration` = 10 s and the same on every coordinator over a store, which the worker times its claim by; D29), `ScheduleInfo { Identifier, Definition (incl. `AllowMultipleInstances`), Owner, State { Enabled, Paused, LastPaused, LastEnabled, Deleted (ActionContexts), LastRun }, Occurrences (live, filled by the `Scheduler` reads; null on a transition's read), Registration/LastUpdate : ActionContext<Reference> }`, `OccurrenceInfo { ScheduledFor, DueAt, Trigger, Status, Attempt (claims so far), Run (current/last), Lease : ExecutionLease { Run, ClaimedBy, Expiry } (only while running), ClaimedAt, LastResult, LastOutcome, Ended (entered a terminal status; retention's age), Domain/JobType/AllowMultipleInstances copies }` (D30, D32), `DomainExclusion { Domain, JobType (null: every job type), Added, OldestDue (filled by the listing) }` (#54, D33), `DomainSettings { Domain, MaximumInstances?, MaximumResumeOccurrences?, LastUpdate }` (null = the default constants 3 / 1,000; bounds 1–100 / 1–100,000; D32), `ScheduleRun` (embeds `Outcome : JobOutcome`, keeps worker-classification `Result`, carries `Occurrence`; `Attempt` one-based), `ScheduledJobContext` (`Occurrence`; `Attempt` one-based), `ScheduleStateRequirement { Enabled, Paused, NextRun }` (registration state, #17), string-constant classes (`OccurrenceStatuses`: PENDING, PAUSED, IN_PROGRESS, PAUSING, CANCELLING, COMPLETED, FAILED, CANCELLED, SKIPPED, with the sets `Live`, `Running` = IN_PROGRESS/PAUSING/CANCELLING and `Terminal` = COMPLETED/FAILED/CANCELLED/SKIPPED; `RunTriggers`, `RunResults` incl. the coordinator's `SKIPPED`/`ABORTED`, `MisfireHandlings`). |
| `Pug.Scheduling.Abstractions` | `IScheduler` (config only), `IExecutionCoordinator` (workers' ONLY surface), `RunNowRefusedException { Schedule, Reason }` (`RunNowRefusals`: `PAUSED`, `DISABLED`, `MANUAL_PENDING`; 409), `ScheduleDeletedException` (any action on a deleted schedule; 409), `SchedulerOptions.LongPauseThreshold` (7 days) for RUN_ALL resumes (the cap is the domain's setting), `ISchedulingAdministration` (domain settings and exclusions; `AdministrationSecurityOperations` `GET_DOMAIN_SETTINGS`/`SET_DOMAIN_SETTINGS`/`GET_DOMAIN_EXCLUSIONS`/`ADD_DOMAIN_EXCLUSION`/`REMOVE_DOMAIN_EXCLUSION` on `SecurityObjectTypes.SchedulingDomain`, qualified by domain, no owner rule; the exclusion listing without a domain keeps only the granted domains), `IExecutionCoordinator.ClaimDueJobAsync( claimant, worker, jobType, domain )` (null domain: a shared claim; D33), `IScheduleRetention` + `ScheduleRetentionOptions { RetentionPeriod 30 d, DeletedScheduleRetentionPeriod 90 d, Interval 1 h; Validate() }`, `ISchedulerWorker` (one worker) / `ISchedulerWorkerRegistry` (the host's workers by number), `IJobPayloadValidator`, `IJobTypeRegistry`, `IdentifierGenerator`, options records, security constants (in Abstractions by user decision). |
| `Pug.Scheduling.JobHandler.Abstractions` | `IScheduledJobHandler` (receives the timeout), `IScheduledJobHandlerFactory` (takes the context), `IScheduledJobHandlerFactoryRegistry` (null when none). Multi-target, depends on Models only. |
| `Pug.Scheduling` | `SchedulingAdministration` facade (domain settings: validate, authorize on the domain, one upsert; exclusions: validate, authorize, one idempotent insert or delete, the listing read in one read unit and then filtered by grant outside it), `ScheduleRetention` (`IScheduleRetention`: pages candidate schedules with plain reads; per schedule and batch of 500, decides on a plain read first and opens a locking unit (lock schedule, read again, `RetentionRules` decides again, delete runs then occurrences) only when something is removable; rows a batch keeps are excluded from the next; deleted schedules past their period with nothing live removed by `DeleteAsync`, decided the same way; one schedule's failure is logged at Error and the sweep moves on), `Scheduler` facade (validation — durations are whole seconds, `SchedulerOptions.MinimumMisfireThreshold` floors misfire thresholds, a specified timeout and `DefaultTimeout` are at least 5 s (`DurationRules.MinimumTimeout`) — defaults, owner-rule-then-ACL authz), `ExecutionCoordinator` (claim — start/re-take/put-back/exhaust/skip — renew, release, report; one write unit per transition; the rotation's cursors per job-type filter under a lock around a pure computation, and the missing-grant log in a concurrent dictionary of (claimant, domain), capped at `MissingGrantLogCapacity` because the claimant is the caller's to name), `RecurrenceCalculator` (Cronos; `GetFirstOccurrence` for registration/recurrence change — an interval's `NotBefore` anchors its grid; `GetNextOccurrence( r, previous, after )` keeps the interval grid phase). **Every rule is a small pure function here**, unit-tested without a database (D30): `ClaimRules.Decide` (`PassOver`/`Retake`/`PutBack`/`Exhaust`/`Start`/`Skip`/`Finish`/`Inconsistent` with the run trigger and `AdvancesChain` (a multi-instance schedule's first claim moves the chain on); it decides by status, never by the schedule's flags; the instance limit: running others ≥ (flag ? the domain's `maximumInstances` : 1) ⇒ PassOver), `ReportRules.Next` (by status: IN_PROGRESS COMPLETED / PENDING + backoff / FAILED; PAUSING COMPLETED / PAUSED; CANCELLING COMPLETED / CANCELLED), `OccurrenceRules.StatusFor` (PAUSED while paused), `OccurrenceRules` (`New`, `IsHeldBy`, `HasAttemptLeft`, `EndedAt`, `IsRevivable` (CANCELLED, never claimed, scheduled after now: what enable revives), `HoldsChain` (live, not MANUAL, and flag off or never claimed: the one rule of who blocks the chain), `NextAfter( schedule, current?, … )`: the next occurrence when the chain moves on — none while another occurrence holds the chain, otherwise after the chain's latest scheduled time), `DefinitionRules.Update` (future occurrences replaced only when the recurrence changed; turning `AllowMultipleInstances` on moves the chain on at once when nothing holds it; a changed job type or flag copied onto every kept occurrence that can become live: the live ones and the revivable ones, `OccurrenceRules.IsRevivable`), `DomainSettingsRules` (`Effective`, `Validate`), `RotationRules.Next( domains, cursor, tried )` (own-held domains first, then the first untried domain after the cursor, wrapping; ordinal order; #54), `ClaimRules.Decide`'s exclusions (a shared claim passes over work a `DomainExclusion` covers by the schedule's job type, except the caller's own running occurrence), `RetentionRules` (`Removable`: terminal, ended before the cutoff, not the chain's latest non-MANUAL, not a future never-claimed CANCELLED; `ScheduleRemovable`: deleted before the cutoff, nothing live), `ManualRunRules.Refusal`, `ManagementRules` (`Pause`, `Resume`, `Enable`, `Disable`, `Delete`, `FirstOccurrence`: each returns the status transitions and creations, or null when its flag is already set; D31), `RecurrenceCalculator.GetLatestOccurrences` (RUN_ALL resume's missed times). Every state-dependent transition is **lock, decide, write** in one `UnitsOfWork.WriteAsync` unit, schedule row before occurrence row: the claim reads one candidate occurrence (`limit 1 … for update skip locked`, excluding those already tried) then the schedule (`RowLock.SkipLocked`), then the domain's settings for the decision (plain read), so it never waits; renewal locks only the occurrence (`RowLock.Wait`); release and report lock the schedule then the occurrence (`Wait`). A candidate that `ClaimRules.Decide` passes over, skips, exhausts, finishes or finds inconsistent, or that fails to claim, is logged and excluded (that occurrence alone; a put-back one is not); a candidate whose schedule row another unit holds (a peer's claim, a report, a management write) or whose schedule was removed (the schedule's `SkipLocked` read returns null) excludes its **whole schedule** from the claim's later candidate reads (`excludedSchedules`, kept across a shared claim's domains), so a held schedule with many due occurrences uses one attempt, not one each, and the claim does not return to it within the claim (user decision, #26: a domain whose only due work is such a schedule answers no job, and the worker polls again after its `PollInterval`); the claim's next attempt then runs (up to `ClaimCandidates`); a claim works one domain at a time (D33): a **dedicated** claim (a domain named) its domain only, its grant checked once; a **shared** claim reads, in one read unit, its held domains (`GetHeldClaimDomainsAsync`) and the first window of at most `ClaimCandidates` due domains from the rotation's cursor, wrapping round to the first domain when the end comes first (`GetDueClaimDomainsAsync`), then tries them in `RotationRules` order, checking `CLAIM_JOBS` per domain outside any unit (a missing grant skips the domain, logged at Error once per claimant and domain, the log capped at `MissingGrantLogCapacity` = 10,000 pairs; a shared claim is never refused for missing grants: it answers no job), moves to the next domain when one yields no job, and reads the next window when every known domain was tried, until it went round once; a candidate read that finds nothing uses no attempt, a window after the first uses one; it throws only when every candidate examined failed. Renew, release and report read the run's domain in a read unit first and check the grant there, then run their write unit. The claim's priority order: own-held domains first, then the rotation (`RotationRules`, C#); within a domain, the held candidates (own first, then the oldest lapse), then the due ones by due time, which lives in the candidate reads' SQL. **Time comes from `ISchedulingClock`**, read through the unit's session inside the unit and after its lock (`GetUtcNowAsync( session )`): `DatabaseClock` (default) or `TimeProviderClock( TimeProvider )` (tests, single host). The facades hold no `TimeProvider`. |
| `Pug.Scheduling.Data.Abstractions` | Schedule-store `IDataSession`: **storage primitives only** — the database's current time (`GetCurrentTimeAsync`); schedules (`InsertAsync`, `GetScheduleAsync( …, RowLock )`, `GetSchedulesAsync` (not deleted ones), `UpdateDefinitionAsync`, `SetPausedAsync( …, lastPaused )`, `SetEnabledAsync( …, lastEnabled )`, `SetDeletedAsync`, `SetLastRunAsync`, `DeleteAsync` (hard: retention and tests only)); occurrences (`InsertOccurrenceAsync`, `GetOccurrenceAsync( …, RowLock )`, `GetOccurrencesAsync( schedules, statuses )` (batched within SQLite's parameter limit), `GetOccurrencesAfterAsync( schedule, after )` (any status), `GetLatestScheduledForAsync( schedule, triggers )`, `GetHeldClaimDomainsAsync( now, holder, jobType, applyExclusions )` (`ClaimDomain( Domain, OwnHeld )` rows on `ixOccurrenceRunning`), `GetDueClaimDomainsAsync( now, jobType, defaultMaximumInstances, applyExclusions, after, wrap, limit )` (a window: a recursive loose index scan over `ixOccurrenceDue`'s domains from `after`, with `wrap` continued by a second scan from the first domain under one `union all` (rows marked `FromFirst`), stopped by the outer `limit` at the limit-th domain with due work, rows in the store's collation order, each domain probed for one due candidate by a scalar subquery with `limit 1`, never `exists`, which Postgres may turn into a semi join reading the whole domain), `GetHeldClaimCandidateAsync`/`GetDueClaimCandidateAsync( …, defaultMaximumInstances, applyExclusions, excluded, excludedSchedules, RowLock )` (`excluded` and `excludedSchedules`: occurrence and schedule identifiers the read leaves out, every occurrence of a listed schedule; a filter by identifier, the caller decides what to list) (with `applyExclusions`, work a `domainExclusion` row covers is left out, the caller's own held occurrence never) (the instance limit in SQL: the domain's stored `maximumInstances` from `domainSettings`, else the caller's default), `UpdateOccurrenceAsync` (writes `Ended`), `SetLeaseExpiryAsync`, `SetOccurrenceCopiesAsync( ids, jobType, allowMultipleInstances )`, `SetOccurrenceStatusAsync( ids, status, ended )`, `DeleteOccurrencesAsync`, `GetSchedulesWithEndedOccurrencesAsync`, `GetEndedOccurrencesAsync( …, excluded, limit )`); `GetDeletedSchedulesAsync`; runs (`InsertRunAsync`, `GetRunAsync`, `GetRunsAsync`, `FinishRunAsync`, `DeleteRunsAsync( occurrenceIds )`); domain settings (`GetDomainSettingsAsync` (plain read), `SetDomainSettingsAsync` (one upsert)); domain exclusions (`GetDomainExclusionsAsync( domain?, dueBy? )` (plain read; `OldestDue` only with `dueBy`), `InsertDomainExclusionAsync` (`on conflict do nothing`), `DeleteDomainExclusionAsync( domain, jobType? )`). No member decides anything; the four claim reads are a pre-filter documented as mirroring `ClaimRules.Decide` (instance limit and exclusions included), and the exclusion listing's `OldestDue` subquery mirrors the exclusion's coverage (documented likewise). Plus `UnitsOfWork` (`ReadAsync`/`WriteAsync`). |
| `Pug.Scheduling.Data.Dapper` | `DapperDataSessionBase`: the schedule store's SQL, `ScheduleRow`, `Compose` and `JsonTypeHandler`, written once for every provider. Its dialect hooks are `LockingReadClause( RowLock )`, `InList( expression, parameter )` (Dapper hands Npgsql a list as one array: `= any(@p)`; SQLite `in @p`), `CurrentTimeExpression` and `ReadTimestamp`. Occurrence statuses appear in SQL as literals from `OccurrenceStatuses`, so both providers match the partial indexes. |
| `Pug.Scheduling.Data.Postgres` / `.SQLite` | Dapper schedule+occurrence+run stores: **shared base + dialect overrides.** Each provider keeps a `DapperDataSession : DapperDataSessionBase` and its own `DapperData` (schema scripts: one version 1 since #53 collapsed versions 1–3; `occurrence` with fillfactor 90 on Postgres and `leaseExpiry` in no index, so heartbeats are HOT updates; partial indexes on PENDING `(domain, dueAt)` and `(domain, jobType, dueAt)` and on the running statuses `(domain)` (`ixOccurrenceRunning`) (the #54 script drops the stage-1 `(dueAt)` index, `ixOccurrenceOldestDue`); the `domainExclusion( domain, jobType, added )` table with the unique expression index `uxDomainExclusion (domain, coalesce(jobType, ''))`; PAUSED rows are in no claim index; `ixOccurrenceEnded (schedule, ended) where ended is not null`, `ixScheduleRunOccurrence`, `ixScheduleDeleted`; `allowMultipleInstances` on schedule and occurrence; the `domainSettings` table; `schedule.lastPaused`, `lastEnabled`, `deleted` as `ActionContext` JSON; script names `Schedule store, stage 3: …`). Postgres: `for update` / `for update skip locked`, `= any(@list)`, `clock_timestamp()` (never `now()`: the transaction's start), timestamps as stored. SQLite: no locking clause in any `RowLock` mode, `in @list`, `strftime( …%f, 'now' )` (the host's clock, milliseconds), D18 UTC stamping on read, and the session's own transaction enlistment (Conventions). SQL changes go in the base; a provider overrides only its dialect. |
| `Pug.Scheduling.Worker` | `SchedulerWorker : BackgroundService` is the pump (claim, pause/resume, `GetInfo`, active/detached counts, state signal); the internal `Work` executes one claimed job (create handler → execute off the pump → heartbeat → dispose → report: the unexecutable guard, lease deadline, replay, timeout/grace/detach, classification, release on shutdown, report retries), and calls back into the worker when it detaches a handler and when that handler ends, so the worker keeps the detached count. **One attended job at a time**: a handler that ignores cancellation is cancelled, given `CancellationGrace`, then **detached** (reported TIMED_OUT, or abandoned without a report on claim loss/shutdown) and disposed when its task ends; at `MaxDetachedHandlers` the worker stops claiming. On shutdown, with the handler stopped (never detached, never claim lost), it releases its claim via `AbandonClaimAsync` (best effort, bounded by `AbandonTimeout`; D27). **Claim lifecycle (D29):** it times its claim on the `Stopwatch` from just before the request (window = `ClaimDuration` − `LeaseTolerance` 0.5 s; confirmed renewals advance it; beat = `Min( HeartbeatInterval, window / 3 )`; the last stretch is waited whole and lapses without re-reading the deadline; a renewal still pending at the deadline is the lapse); unrenewed through the deadline, answered false, or refused ⇒ claim lost. A `ClaimDuration` under `MinimumClaimDuration` (1 s) fails the run unexecuted. It does not claim again until the report is settled (an unconfirmed report is retried every `PollInterval` until the lease deadline, `TIMED_OUT` included: the coordinator never compares a run with its timeout), and waits `PollInterval` first when the report was not recorded (an immediate claim would re-take its own occurrence as a new run). **Unrecorded successes are replayed:** a SUCCEEDED outcome not recorded (dropped, not held, or completed after the claim was lost) goes into `UnrecordedSuccesses` (public, keyed by `( Schedule, ScheduledFor )` normalized to UTC microseconds; 24 h, 1,000 entries; forgotten only once recorded; dropped on a changed `JobType`/`Payload`), and a later claim of the occurrence (a re-take — the holder may re-take once beyond `MaximumAttempts` for this — or a claim after a put-back) reports it without running the handler or a heartbeat. One store per coordinator instance, shared by the host's groups (`CreateRegistry`); null constructor argument = a private one. **It never pauses itself**: a refused (`NotAuthorized`) renewal or report is retried like any unconfirmed failure — a renewal until the lease deadline (then lost, `Lapsed`, Error naming `RENEW_CLAIM`), a report until the lease deadline (then dropped, Error) — with no release; a refused claim makes the pump wait `RefusedPollRetryInterval` (1 min) and sets `Fault = CLAIM_REFUSED` until a claim is answered (one Error per episode, Information on recovery). Only an operator pauses a worker. Constructed with its host-wide worker number and claiming as `( Claimant, number, JobType, Domain )` (`WorkerOptions.Domain`: null for a shared group, otherwise not blank; log lines name it, or `shared`); pause/resume via `ISchedulerWorker`, fully defensive against third-party handlers. `WorkerOptions` (`Claimant` = machine name by default, `Workers`, `JobType`, `PollInterval`, `RefusedPollRetryInterval` = 1 min, `HeartbeatInterval`, `CancellationGrace` = 10 s, `MaxDetachedHandlers` = 2, `AbandonTimeout` = 5 s, `Validate()` incl. `TimerBounds`); `SchedulerWorkerRegistry`. |
| `Pug.Scheduling.Worker.DependencyInjection` | net10.0 worker-host DI: `AddSchedulingWorkers( options, coordinator )` — once per worker group; numbers 1..N host-wide in registration order (accumulator singleton), one `IHostedService` singleton per worker (never `AddHostedService`: it dedups), optional per-group coordinator factory, registers `ISchedulerWorkerRegistry`; `AddScheduledJobHandler<T>(jobType)` (keyed scoped, one DI scope per run), `AddScheduledJobHandlerFactory<T>`; internal registry and scoped-handler wrapper. References no `Pug.Scheduling`/Data. Handler registration does not mark a type schedulable. |
| `Pug.Scheduling.WebApi.Models` | Every HTTP surface contract — `BadRequestResultInfo`, `RunNowRefusedResultInfo` (the 409 body of a refused run-now), `ScheduleDeletedResultInfo` (the 409 body of an action on a deleted schedule, reason `DELETED`), `ScheduleRegistration { Definition, State }` (the registration body), `DomainSettingsRequest { MaximumInstances?, MaximumResumeOccurrences? }` (the domain settings PUT body), `JobRunClaimRequest` (with `Domain`; empty means a shared claim), `JobRunCompletion`, `ApiBasePaths` (default base paths and their normalization, shared by servers and clients). Referenced by `.WebApi` and `.Client` projects; carries no ASP.NET dependency. |
| `Pug.Scheduling.WebApi` | `MapSchedulingEndpoints()` (`schedules/…`), `MapSchedulingAdministrationEndpoints()` (`schedulingDomains/settings?domain=`, GET and PUT; `schedulingDomains/exclusions?domain=&jobType=`, GET (domain optional), PUT and DELETE (no job type: every job type); the domain is a query value, since a route segment cannot carry a `/`; `SchedulingAdministrationEndpointOptions`) and `MapExecutionCoordinatorEndpoints()` (`executionCoordinator/…` — claims, `leaseRenewal`, `abandonment`, `completion` — the out-of-process worker transport; operations `CLAIM_JOBS`, `RENEW_CLAIM`, `ABANDON_CLAIM`, `REPORT_COMPLETION`). Each extension carries its own route prefix — the host's routes are not the scheduler's alone. Each takes optional `SchedulingEndpointOptions` / `ExecutionCoordinatorEndpointOptions` (`BasePath`, `AuthorizationPolicies`; D28), maps under a `RouteGroupBuilder` it returns, and applies `ApiAccess.RequireAuthenticatedPrincipal` once on the group (the host's policies or `DefaultPolicy`, plus the authenticated-caller-with-principal filter, which needs `ISecurityManager` in DI). The facades' exceptions map to statuses once, in `FacadeResults.TranslateAsync`, which wraps every facade call (no per-handler `try/catch`). Targets `net8.0;net10.0` (`MapGroup`); references only Abstractions/Models. |
| `Pug.Scheduling.Worker.WebApi` | `MapSchedulerWorkerEndpoints()` (`workers`, `workers/{worker}`, `workers/{worker}/pause|resume`; the list shows only workers whose claimant the caller may view); takes `SchedulerWorkerEndpointOptions` likewise; compiles WebApi's `ApiAccess.cs` as a linked source file rather than referencing that package. Targets `net8.0;net10.0`. Its own package so an out-of-process worker host references nothing it does not need. |
| `Pug.Scheduling.Client` | `SchedulerClient` / `SchedulingAdministrationClient` / `ExecutionCoordinatorClient` over the 1e routes (optional `basePath`, default from `ApiBasePaths`; D28); reproduces the facades' exceptions so callers cannot tell local from remote; every raw-response call goes through `ApiFailures.EnsureSuccess`, since Pug.HttpApiClient 0.6.0 returns unlisted failure statuses (503, 504, 429, 408) as responses. References Abstractions, WebApi.Models, `Pug.HttpApiClient` and `Pug.Application.Security.Abstractions` — a worker host must not pull in ASP.NET. |
| `Pug.Scheduling.DependencyInjection` | `AddScheduling` (registers `IScheduler`, `ISchedulingAdministration`, `IExecutionCoordinator`; also `TryAddSingleton<ISchedulingClock, DatabaseClock>`: a host's own `ISchedulingClock` wins, a registered `TimeProvider` does not), `AddJobPayloadValidator<T>`, `AddSchedulableJobType`, `AddScheduleRetention( ScheduleRetentionOptions )` (opt-in: `IScheduleRetention` + the internal `ScheduleRetentionService` hosted service, sweeping at start-up then every `Interval`). |
| `benchmarking/Pug.Scheduling.ClaimMeasurement` | The claim's measurement harness (issues #14, #26, #54; D33): a console program that starts N execution coordinators against Postgres 17 in Testcontainers and reports claims per second, latency, empty claims while work remained, and when each small domain was first served. In `Pug.Scheduling.slnx` (folder `/benchmarking/`), so the build gate keeps it compiling; neither packed nor run by the tests. How to run it: its `README.md`. |

## Domain invariants (do not regress)

- Workers never touch data stores — only `IExecutionCoordinator`.
- A schedule's position is its occurrence rows (D30): status, due time, attempts, lease and last
  report per occurrence. The execution lease lives on the occurrence row (`run`, `holder`,
  `leaseExpiry`) and is written only inside the coordinator's transitions. `occurrence.run` with the
  holder is the authority for renewal, release and report (`OccurrenceRules.IsHeldBy`; a run of an
  earlier claim of the occurrence is refused); `scheduleRun.occurrence` is the lookup,
  `ScheduleRun.ClaimedBy` audit only. A lapsed lease stays until a claim reaches the occurrence and
  puts it back. The recurrence's occurrences form one chain per schedule; who blocks it is one rule,
  `OccurrenceRules.HoldsChain` (live, not MANUAL, and the schedule single-instance or the occurrence
  never claimed). A next occurrence is created only by a transition after which nothing holds the
  chain (a conclusion, a skip, an exhaust; for a multi-instance schedule also the first claim), after
  the chain's latest scheduled time, and never after a MANUAL one (D32).
- Every multi-statement unit is atomic on both providers (SQLite through its session's own
  enlistment), and every write that depends on the schedule's state locks the rows first and decides
  on what it locked. Lock order: schedule row before occurrence row; every status change and every
  occurrence insert holds the schedule's lock; the claim waits for nothing (skip locked).
- No business logic in the data access layer: sessions read, lock and write by identifier. The claim
  reads and the exclusion listing's `OldestDue` subquery are the only SQL that mirrors a rule: the
  claim reads as a documented pre-filter of `ClaimRules.Decide`, reading the occurrence table alone (no
  schedule flags), and `OldestDue` as the exclusion's coverage, shown to an administrator and deciding
  nothing.
- The management actions keep the occurrences' statuses in step with the schedule's flags (D31), and
  the claim relies on it: paused ⇒ no PENDING or IN_PROGRESS; not paused ⇒ no PAUSED or PAUSING;
  enabled and not deleted ⇒ no CANCELLING (delete leaves `enabled` as it was); deleted ⇒ nothing live
  but CANCELLING; disabled with cancel ⇒ no PENDING or PAUSED; disabled with keep ⇒ no live future
  occurrence. Pause always pauses (kept work included); resume always releases (even while disabled);
  each action is a no-op when its flag is already set (a second disable too, whatever its `keep`).
  RUN_ALL resume runs the missed occurrences — never-claimed PAUSED heads at or before now, then the
  inserted times after the latest occurrence — and its count (needed past `LongPauseThreshold` when
  anything was missed, or past the domain's cap `DomainSettings.MaximumResumeOccurrences`; ignored
  when nothing was) is how many run, most recent first;
  a head the count misses is SKIPPED with a SKIPPED run. FIRE_ONCE and SKIP resume insert nothing.
  **Terminal statuses never change, with one exception:** enable revives the future, never-claimed
  CANCELLED occurrences of a disable (PENDING, or PAUSED while paused); it creates an occurrence only
  when it revived none and nothing holds the chain. A recurrence change deletes every never-claimed
  future occurrence, CANCELLED ones included. Under RUN_ALL, `NextAfter` never steps to a time at or
  before `LastEnabled`. Delete is soft: readable, unlisted, every other action refused with
  `ScheduleDeletedException` (409), its run finishes as CANCELLING; retention removes it after
  `DeletedScheduleRetentionPeriod` once nothing is live (D32).
- `Owner` is not part of `ScheduleDefinition`; assigned at registration (defaults to current
  principal), immutable. Owner rule: `Type == "USER" && Identifier == current` — covers creating
  own schedules (no ACL) and view/modify/delete of owned schedules. Registering on behalf of
  another owner checks `CREATE_ON_BEHALF` against the owner principal (`Type`/`Identifier` =
  owner's, `Domain` = definition's); there is no `CREATE` operation. Domain is immutable.
- Idempotency key is `(Schedule, ScheduledFor)`, carried by the occurrence: every claim of it (a
  retry, a re-take by its holder, a claim after a put-back) is a new run with a higher attempt, and
  the interrupted run is finished `ABORTED`. Every claim uses an attempt (`attempt < MaximumAttempts`
  to claim; the holder may re-take once at the limit); a lapsed occurrence with none left, or a claim
  beyond, is FAILED. A release on shutdown gives the attempt back. Misfire classification applies
  only to a never-claimed (no last run), non-MANUAL PENDING occurrence; every claim after the first
  carries RETRY.
- **The instance limit** (D32): an occurrence is not started while as many other occurrences of its
  schedule run (IN_PROGRESS, PAUSING, CANCELLING; MANUAL included) as the limit: 1, or the domain's
  `DomainSettings.MaximumInstances` when `AllowMultipleInstances`. A lowered limit stops no run. The
  domain's settings are a plain read in the deciding unit (claim, resume), never locked or skipped;
  their defaults are constants (3, 1,000) so every host sharing a store agrees. The claim's SQL applies
  the same limit (a subquery on `domainSettings`, the default passed in), so a domain whose due work is
  all at its limit is never chosen.
- **Claims are partitioned by domain** (D33, #54). A dedicated claim (a domain named) works in its
  domain only and ignores exclusions; a shared claim (none named) tries its own held domains first,
  then the rotation from the cursor its coordinator instance keeps per job-type filter (an own-held
  domain is no turn: the cursor moves only for a rotation choice, at the choice, under `_cursorLock`),
  reading the due domains in windows of `ClaimCandidates` from the cursor, so no claim reads every
  tenant at once, and going round once before it answers no job.
  Exclusions (`domainExclusion`) apply to shared claims only, never to the caller's own running
  occurrence (the D29 replay depends on that re-take); they are not permissions, and excluded work
  without a dedicated group is never claimed (`DomainExclusion.OldestDue` shows it). The domain reads
  and the candidate reads apply them as a pre-filter by the occurrence's job-type copy;
  `ClaimRules.Decide` decides by the schedule's job type as locked, reading the domain's exclusions
  as a plain read in its unit, like the settings.
- **Copies:** every occurrence that can become live (the live ones and the revivable ones,
  `OccurrenceRules.IsRevivable`) carries the definition's current job type and flag.
- **Retention** (D32, opt-in, in-process only): an occurrence's age is `occurrence.ended`, set by the
  C# callers when it enters a terminal status and cleared by enable's revival. Never removed: a live
  occurrence, the chain's latest non-MANUAL occurrence (else a removed time could be re-created and
  run again), a future never-claimed CANCELLED one, the schedule's `LastRun`. Runs go with their
  occurrence. A deleted schedule is removed whole once its own period passed and nothing of it is live.
- Run-now creates a MANUAL occurrence due now: accepted while a run is in progress (it waits for the
  instance limit: one run of a single-instance schedule at a time), refused (`RunNowRefusedException`, 409) while disabled, paused, or while a
  MANUAL occurrence is PENDING or PAUSED; retried like any occurrence; no priority (due-time order); its conclusion
  creates nothing. A definition update replaces future occurrences only when the recurrence changed,
  and keeps due, running and retrying ones.
- Handlers are third-party: escaping exceptions / null returns become unsuccessful `JobOutcome`s;
  timeouts are worker-enforced; claim loss or shutdown ⇒ abandon without reporting (a shutdown with the handler stopped also releases the claim, D27). A worker
  attends a single job at once; a handler that ignores cancellation is detached (it may overlap its own
  retry) and counted in `DetachedJobs`.
- The worker never *attends* a run past its claim and never polls while it still holds one (D29): its
  own lease deadline (`ClaimDuration` − 0.5 s, from before the request) stops the run unreported (a
  handler that ignores cancellation is then detached and may run on, D25), and the next claim waits
  for the report to be settled, then `PollInterval` too when it was not recorded (polling would
  re-take its own occurrence, D20). Coordinator failures
  are classified once, on `IExecutionCoordinator`: refused (`NotAuthorized`) / not held / unconfirmed.
  A refusal is retried like any other failure (a security provider failing closed reads exactly like a
  missing grant), so the worker never pauses itself; a refused claim only slows its polling
  (`RefusedPollRetryInterval`) and shows `WorkerInfo.Fault = CLAIM_REFUSED`.
- All times UTC; cron in the recurrence's IANA time zone via Cronos.
- Endpoints make no grant decisions — the facades do. The group applies the host's policies for that
  API, or its `DefaultPolicy` when none are given (a transport gate: who may call it at all, D28), and
  always requires an authenticated caller with a principal. `Scheduler` runs owner-rule-then-ACL;
  `ExecutionCoordinator` checks `CoordinatorSecurityOperations` qualified by **claimant identity and
  domain** (`{ Domain, EXECUTION_COORDINATOR, claimant }`: a dedicated claim's domain, each domain a
  shared claim tries, the run's domain for renew, release and report, read in a read unit before the
  write unit; D33), never in the endpoints (an in-process worker must be held to the same grants as a
  remote one), and never inside a unit of work or under a row lock. A run that does not exist has no
  domain and is answered as before (not held, unknown) without a check. A shared host's "any domain"
  grant is the security provider's to express. Pug.Authorized falls back from (domain, type, claimant) to
  (domain, type), to (domain) (both let a host act as every claimant in that domain), to the operation
  on no object, which covers every domain and every claimant: a shared host's grant. Grant a dedicated
  host on the full qualifier. A shared claim is never refused for missing grants (it answers no job; a
  claimant granted nowhere shows only through the missing-grant Errors, never as `CLAIM_REFUSED`); a
  dedicated claim is refused without its domain's grant. A run that does not exist is answered before
  any check, so an ungranted caller can tell existing run identifiers (random) from unknown ones:
  accepted (D33).
  Endpoints only require an authenticated caller with a principal (always, plus those policies)
  and map `NotAuthorized`/`Unknown*Exception`/
  `ArgumentException` to 403/404/400 (and `ClaimNotHeldException`/`RunNowRefusedException` to
  409). That mapping lives once, in `FacadeResults.TranslateAsync`, around each facade call: a route cannot miss one. The lone exception is worker management, whose
  `ISchedulerWorker` has no facade behind it.
- The coordinator skips the check when `ISecurityManager` reports no principal. Under no
  supported configuration does a call through the `Map…Endpoints` reach it that way: every API
  group carries an endpoint filter (`ApiAccess`) that refuses an unauthenticated caller (401) or
  one `ISecurityManager` maps to no principal (403), whatever the policies admit and even under
  `.AllowAnonymous()`. Policies: no names → the host's `DefaultPolicy`; names → an inline
  authenticated-user policy **plus** the named ones. The filter makes no grant decision; do not
  regress it. Any other transport in front of the coordinator (a host's controller, gRPC, a
  message consumer) must establish a principal itself, or every coordinator grant is skipped. An in-process worker needs no service identity. `Scheduler` still requires a principal — it
  derives `Owner` and audit contexts from it.
- Every HTTP surface contract belongs in `Pug.Scheduling.WebApi.Models` — not in Models (they
  describe the transport, not the domain) and not in a `.WebApi` package (a worker host's client
  must not pull in ASP.NET).
- Worker numbers are host-wide and deterministic (registration order); the lease holder is
  `claimant/number`, so a restarted host with the same claimant re-takes its own claimed occurrences
  even while their leases are live. Two worker processes on one machine must set distinct claimants (D20).
- One clock for every store-facing decision: due-ness, misfire, lease expiry, run and audit
  timestamps are read from `ISchedulingClock` inside the deciding unit, after its row lock — never
  from the host clock (`DateTime.UtcNow`, `TimeProvider`) in the facades. The default is the
  database's clock; a `TimeProviderClock` makes several hosts skew-sensitive again (D23).
- All times are UTC and say so: the SQLite sessions stamp `DateTimeKind.Utc` on read, matching
  Postgres `timestamptz`. Do not regress this — the two providers must agree.

## Conventions

Tabs; block-scoped namespaces; spaces inside parens `Method( arg )`; `.ConfigureAwait( false )`
in library code; `[DataContract]` records with the `#if NET5_0_OR_GREATER init/set` accessor
pattern; data access via `UnitsOfWork`: `ApplicationDataProvider.ReadAsync/WriteAsync( ( session,
context ) => …, context: new { … } )`, which are `ExecuteAsync`/`PerformAsync` in a `RequiresNew` scope.
`ReadAsync` runs at RepeatableRead, for pure reads; `WriteAsync` runs at ReadCommitted, for every
unit that writes. A write unit that acts on what it read locks the row first with a `RowLock` mode (a storage primitive; the caller picks it). `Wait` — Postgres `select … for update` — for every transition but one: the claim's candidate read and its schedule lock are `SkipLocked` — `for update skip locked` — which reads a held row as null (or skips it), so the claim moves to the next candidate instead of queuing (D23, #14, #26, D30). Never skip anywhere else: a held row would read as "not held" or "missing" and a renewal, completion or management write would wrongly abandon or refuse. SQLite maps both to no clause: its `IMMEDIATE` write unit already serializes writers, so there is no row contention to wait on or skip. Nothing in
the domain layer begins or commits a transaction. **SQLite enlists itself** (the Pug.Sal pattern):
Microsoft.Data.Sqlite ignores `TransactionScope`, so its `DapperData` enlists every session created in
a scope. A write unit begins `IMMEDIATE`, taking the write lock up front, and a read unit begins
deferred; both commit in phase one. Postgres must not copy this: Npgsql enlists natively. SQL lives once in `DapperDataSessionBase`; a provider overrides only dialect hooks (never regenerate a provider by `sed`). Hosts on SQLite need WAL mode and must apply `GetSchemaUpgradeScripts()` in group order. Schema
changes before the first release go into version 1 under new script names (D30), not into new versions.
Contracts multi-target `net6.0;net8.0;net10.0` (the two `.WebApi` packages are `net8.0;net10.0`, D28),
implementations `net10.0`; the two API packages (`.WebApi`, `.Worker.WebApi`) `net8.0;net10.0`. Tests: xUnit, per-fixture databases migrated by DbUp from
`GetSchemaUpgradeScripts()`; Moq only for `ISecurityManager`. Store-backed suites are abstract
generics over `IScheduleDatabaseFixture` with a `Sqlite…` and a
`Postgres…` subclass each (Postgres: one shared Testcontainers server, a database per fixture);
the HTTP/API suites run on SQLite only. Test helpers touch the store through `UnitsOfWork`. The facades under test take a
`TimeProviderClock( ManualTimeProvider )`, and lease lapse is simulated by advancing it past
`LeaseDuration`; each coordinator test claims within a job type and domain of its own (the database
is shared by the class; a shared claim for any job type would be offered other tests' domains, so such
a test makes a dedicated claim); the database clock has its own tests (`SchedulingClockTests`, and a skewed-host
claim in `ExecutionCoordinatorTests`). DbUp sorts
scripts by name, so fixtures pass `RunGroupOrder` to keep the version/sequence order.

## Workflow requirement

Work proceeds in sub-phases with a **pause for user verification after every sub-phase**.
Current status and next steps: end of `docs/DECISIONS.md`.
