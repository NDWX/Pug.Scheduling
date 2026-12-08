---
name: scheduling-concepts
description: Use when designing with, explaining or debugging Pug.Scheduling (the tenant-aware, database-backed job scheduler), i.e. understanding schedules, runs, owners and execution leases, the roles of IScheduler, IExecutionCoordinator, workers and job handlers, the claim, execute, heartbeat and report lifecycle, at-least-once execution and the (Schedule, ScheduledFor) idempotency key, occurrences (their statuses, attempts, re-take and put-back of crashed runs), pause, resume, disable, enable and soft delete as changes to occurrences, triggers (SCHEDULE, MISFIRE, RETRY, MANUAL), misfire policies (FIRE_ONCE, SKIP, RUN_ALL), retry backoff, run-now, several instances of one schedule (AllowMultipleInstances) and the per-domain settings (DomainSettings), retention of ended occurrences and deleted schedules, the scheduling clock, or deciding whether Pug.Scheduling can do something at all. Start here, then load the sibling skill for the task.
---

# Pug.Scheduling concepts

Pug.Scheduling is a library. It stores **schedules** (a recurrence, a job type and an opaque payload, owned by a principal, in a tenant `Domain`) in one database, works out when each is due, and hands due occurrences to **workers**, which run them through **job handlers** and report back. It never executes anything itself, and workers never touch the database.

Everything below is enforced by the library. The sibling skills say how to wire and call it.

## The model

**`ScheduleInfo`** (`Pug.Scheduling.Models`), one row per schedule:

| Section | Holds | Who writes it |
|---|---|---|
| `Identifier` | From the host's `IdentifierGenerator` | Registration |
| `Definition` (`ScheduleDefinition`) | `Domain`, `Name`, `JobType`, `Payload` (a JSON string, opaque to the scheduler), `Recurrence`, `MisfirePolicy`, `RetryPolicy`, `Timeout`, `AllowMultipleInstances` (false by default: one run at a time) | The API caller (register, update) |
| `Owner` (`Pug.Effable.Reference { Type, Identifier }`) | The principal the job runs on behalf of. Not part of the definition: set at registration, never changes | Registration |
| `State` (`ScheduleState`) | `Enabled`, `Paused`, `LastRun`, and who did it and when: `LastPaused`, `LastEnabled`, `Deleted` (null while not deleted) | The scheduler and coordinator only |
| `Occurrences` (`OccurrenceInfo[]`) | The live occurrences (below), filled when the schedule is read through `IScheduler`; what the schedule still owes | The scheduler and coordinator only |
| `Registration`, `LastUpdate` | `ActionContext<Reference>` audit stamps | Register, update |

- `State.LastRun` (`RunSummary { Started, Finished, Result }`) is the last finished or skipped run.
- `Domain` and `Owner` never change after registration.

**`OccurrenceInfo`**, one row per occurrence: a record that the schedule must run at a given time (docs/design/occurrences.md in the repository):

| Field | Meaning |
|---|---|
| `ScheduledFor` | The time the recurrence produced (or the request time of a `MANUAL` one). With the schedule, the idempotency key; it never changes |
| `DueAt` | When it may next be claimed: `ScheduledFor`, except while a retry waits out its backoff, or after it was put back or released |
| `Trigger` | `SCHEDULE` (the recurrence) or `MANUAL` (run-now) |
| `Status` | `OccurrenceStatuses`, live: `PENDING` (claimable once due), `PAUSED` (held by a pause), `IN_PROGRESS` (claimed), `PAUSING` / `CANCELLING` (still running, but the schedule was paused / disabled or deleted); terminal: `COMPLETED`, `FAILED`, `CANCELLED`, `SKIPPED` |
| `Attempt` | Claims so far: 0 until claimed, then 1, 2, … Every claim uses one, a crashed worker's included |
| `Run`, `Lease` | Its current or last run; the lease (`Run`, `ClaimedBy` = `"claimant/number"`, `Expiry`) only while `IN_PROGRESS` |
| `LastResult`, `LastOutcome` | The last report; cleared by each claim |
| `Ended` | When it reached a terminal status (null while live); retention measures its age from it |

The recurrence's occurrences form one chain per schedule. An occurrence **holds the chain** while it is live and not `MANUAL`: in any live status for a single-instance schedule, only while never claimed for one that allows multiple instances. A conclusion (`COMPLETED`, or `FAILED` with no attempt left) creates the next one, after the chain's latest scheduled time, unless another occurrence holds the chain (after a recurrence change, the new recurrence's first ends the old chain), the concluded one was `MANUAL`, or the recurrence is exhausted (past `NotAfter`). With `AllowMultipleInstances`, the **first claim** of an occurrence moves the chain on instead, so the next one can start while it runs.

**`DomainSettings`**, one row per configured domain, managed through `ISchedulingAdministration`: `MaximumInstances` (how many occurrences of one multi-instance schedule run at once; default 3, from 1 to 100) and `MaximumResumeOccurrences` (the most missed occurrences a `RUN_ALL` resume runs; default 1,000, from 1 to 100,000). A null setting, or a domain never configured, means the default.

**`ScheduleRun`**, one row per claim of an occurrence (the audit trail):

| Field | Meaning |
|---|---|
| `Identifier`, `Schedule`, `Occurrence`, `Domain` | The run, its schedule and occurrence, and the schedule's domain |
| `ScheduledFor` | The occurrence's scheduled time (UTC), not when the run started |
| `Attempt` | Which claim of the occurrence this run is: 1, 2, … (0 for a `SKIPPED` record) |
| `Trigger` | `RunTriggers`: `SCHEDULE`, `MISFIRE`, `RETRY`, `MANUAL` |
| `Started`, `Finished` | `Finished` is null while the run is in progress |
| `Result` | `RunResults` (`Pug.Scheduling.Common`): `SUCCEEDED`, `FAILED`, `TIMED_OUT` (reported); `SKIPPED`, `ABORTED` (the coordinator's: an interrupted run, whose occurrence was re-taken, put back or released). Null while in progress |
| `Outcome` | The handler's `JobOutcome { Successful, Details, Error }`. Null in progress, and for `SKIPPED` and `ABORTED` runs |
| `ClaimedBy` | The worker that claimed it (audit only) |

`(Schedule, ScheduledFor, Attempt)` is unique among runs that were not `ABORTED`. A delete is soft: a deleted schedule keeps its occurrences and runs.

## Roles

| Role | Type (package) | Does |
|---|---|---|
| Management | `IScheduler` (`Pug.Scheduling.Abstractions`), implemented by `Scheduler` (`Pug.Scheduling`) and `SchedulerClient` (`Pug.Scheduling.Client`) | Register, read, update, delete, pause, resume, enable, disable, run-now, run history. Configuration only: it never executes |
| Administration | `ISchedulingAdministration`, implemented by `SchedulingAdministration` and `SchedulingAdministrationClient` | A domain's settings (`DomainSettings`), for the domain's operators |
| Retention | `IScheduleRetention`, implemented by `ScheduleRetention`; opt-in hosted service `AddScheduleRetention` | Removes ended occurrences and their runs after `RetentionPeriod` (30 days), deleted schedules after `DeletedScheduleRetentionPeriod` (90 days). In-process only |
| Execution coordination | `IExecutionCoordinator` (`Pug.Scheduling.ExecutionCoordinator.Abstractions`), implemented by `ExecutionCoordinator` and `ExecutionCoordinatorClient` (`Pug.Scheduling.ExecutionCoordinator.Client`) | Claim, renew, abandon, report. **The workers' only surface.** Due-ness, misfire, retry and next-occurrence rules all live behind it |
| Worker | `ScheduleWorker` (`Pug.Scheduling.Worker`), a hosted service | Polls the coordinator, runs one attended job at a time, heartbeats, reports |
| Job handler | `IScheduledJobHandler` + `IScheduledJobHandlerFactory` (`Pug.Scheduling.JobHandler.Abstractions`) | Your code: executes one run of a job type and returns a `JobOutcome` |

Both facades are the same contract in-process and over HTTP, exceptions included. A worker cannot tell whether its coordinator is local or remote.

## The run lifecycle

1. **Poll.** An idle worker calls `ClaimDueJobAsync( claimant, worker, jobType, domain )` every `PollInterval` (10 s by default), and again at once after finishing a job. `jobType` null claims any type. `domain` is its group's `WorkerOptions.Domain`: a **dedicated** claim names one domain, a **shared** claim (null) names none.
2. **Claim.** A dedicated claim works in its domain only. A shared claim reads the domains with claimable work and tries them in turn: first the domains where this worker holds a running occurrence (to re-take its own work), then a **rotation** that the coordinator instance keeps per job-type filter, starting after the domain it last offered. So one tenant's backlog never holds every claim, and concurrent claims are offered different domains. In a domain, the coordinator examines its candidates one at a time, each in one transaction: it locks the occurrence and its schedule (passing over either when another transaction holds it), decides at the clock's current time, and acts. A domain that yields no job is left for the next one. When skipping finds nothing in a domain, it reads once more, waiting for a held schedule row. It returns the first job it can hand out, or null once no domain has work left for it, once `ClaimCandidates` (default 10) tries were used (failed or inconsistent candidates, and extra windows of domains), or once a misfire SKIP limit ended its turns (DECISIONS D33, D34).
3. **Execute.** The worker creates a handler through the job type's factory and calls `ExecuteAsync( context, timeout, cancellationToken )`.
4. **Heartbeat.** Every `HeartbeatInterval` (30 s by default, capped at a third of the worker's window, the lease less 0.5 s) the worker calls `RenewClaimAsync`, which pushes the lease to now + `LeaseDuration` (2 min by default; the claim carries it as `ClaimDuration`). The worker also times the claim on its own clock: with no renewal confirmed within `ClaimDuration` less 0.5 s, or a renewal answered `false`, the claim is lost, and the worker cancels the handler and never reports.
5. **Report.** `ReportCompletionAsync( run, claimant, worker, result, outcome )` finishes the run, clears the lease and concludes the occurrence (creating the next) or returns it to `PENDING` for a retry, all in one transaction. The worker claims nothing else until the report is settled; one that does not get through is retried until the lease runs out, then dropped. After a report that was not recorded, the worker waits `PollInterval` before its next claim. A success it could not record is remembered and replayed when the occurrence is claimed again on the same host (step 3 is skipped).
6. **Dispose.** The worker disposes the handler, whatever happened.

What a claim does with a locked candidate occurrence:

| The candidate | Claim action |
|---|---|
| Its schedule is now of another job type | Nothing (the claim otherwise decides by status alone: the management actions keep the statuses in step with the schedule's flags) |
| A shared claim, and an exclusion of the domain covers the schedule's job type, unless this same worker holds the occurrence | Nothing: left to the domain's dedicated claims |
| `PAUSING` or `CANCELLING`, lapsed or held by this same worker | **Finish** it: `PAUSED` or `CANCELLED`, its run `ABORTED`; not run again |
| `IN_PROGRESS`, held by this same worker (`claimant/number`) | **Re-take**: a new run, the previous one finished `ABORTED`; allowed once beyond `MaximumAttempts`, then the occurrence is `FAILED` |
| `IN_PROGRESS`, lease lapsed | **Put back** to `PENDING`, due now (the run `ABORTED`), then claimed like any other; with no attempt left, `FAILED` |
| `IN_PROGRESS`, live lease of another worker | Nothing |
| `PENDING`, not yet due, or the schedule's instance limit reached: one running occurrence (`IN_PROGRESS`, `PAUSING`, `CANCELLING`, `MANUAL` ones included), or the domain's `MaximumInstances` with `AllowMultipleInstances` | Nothing |
| `PENDING`, no attempt left | `FAILED` |
| `PENDING`, claimed before (it has a last run: a retry, or put back or released) | Start a `RETRY` run, however late |
| `PENDING`, `MANUAL`, or late by no more than `MisfirePolicy.Threshold` | Start a run with the occurrence's trigger; a multi-instance schedule's first claim of an occurrence of the recurrence also creates the next one |
| `PENDING`, never claimed, late by more | `FIRE_ONCE`/`RUN_ALL`: start a `MISFIRE` run. `SKIP`: mark it `SKIPPED` (with a `SKIPPED` run record) and create the next, without executing |

## Guarantees

- **At-least-once, never exactly-once.** An occurrence runs again when a worker crashes, or when renewals fail for longer than the lease: whichever claim next reaches it after the lease lapses puts it back, and it is claimed again as a new run. When a completion report cannot be delivered before the lease runs out, the outcome is dropped and the occurrence claimed again, at most once per lease plus `PollInterval`: a failure runs again, while a success is replayed without running the handler if the occurrence comes back to the same host (in memory only; after a restart or on another host it runs again).
- **A refusal is retried, never parked on.** A coordinator refusal (403) is retried like any failure: a refused renewal until the claim's deadline (then the claim is lost), a refused report until the lease runs out (then the outcome is dropped, and a success is replayed when the occurrence is claimed again on this host), a refused claim every `RefusedPollRetryInterval` (1 min), shown as `WorkerInfo.Fault` = `CLAIM_REFUSED`. A security provider failing closed refuses exactly as a missing grant does, so the worker never pauses itself; a grant that really is missing therefore costs repeated claims (once per lease plus `PollInterval`) until it is granted: without `RENEW_CLAIM` every run longer than the window is cut and executed again; without `REPORT_COMPLETION` the job runs once and its success is replayed.
- **Idempotency key: `(Schedule, ScheduledFor)`.** Every re-execution of an occurrence (a re-take, a put-back, a retry) carries the same `ScheduledFor` and `Occurrence`, with a new `Run` and a higher `Attempt`. Handlers key external side effects on it.
- **Every claim uses an attempt.** A worker that keeps crashing on the same handler uses up the occurrence's attempts, and the occurrence is `FAILED`. Releasing a claim on shutdown gives the attempt back.
- **One run per schedule at a time, unless it allows several.** No occurrence is claimed while another of its schedule is running (`IN_PROGRESS`, `PAUSING` or `CANCELLING`). Occurrences that come due during a long run are coalesced or run afterwards (see misfire policies), never in parallel. The exceptions: a detached handler (below), and a schedule with `AllowMultipleInstances`, of which up to the domain's `MaximumInstances` (3 by default) run at once. Lowering that limit stops no run; it only refuses new starts until fewer run.
- **One attended job per worker.** A handler that ignores cancellation for longer than `CancellationGrace` (10 s by default) after its timeout, claim loss or host shutdown is **detached**: the worker reports it `TIMED_OUT` (on a timeout) or abandons it, and moves on. A detached handler can overlap its own retry or a re-execution elsewhere.
- **Restart takeover.** A restarted worker host with the same claimant and worker numbers re-takes its own claimed occurrences at once, without waiting for their leases.
- **Graceful shutdown releases the claim** when the handler has stopped, so the occurrence is due again immediately rather than after the lease, with its attempt given back (DECISIONS D27, D30).
- **Every state change is lock, decide, write** in one transaction (D23, D30): the schedule's row, then the occurrence's. Concurrent coordinators and management calls cannot interleave inside a transition.

## Domains: dedicated and shared claims, exclusions

A schedule's `Domain` is, in practice, a tenant (DECISIONS D33, `docs/design/domain-partitioned-claims.md`).

- **A dedicated worker group** (`WorkerOptions.Domain` set) claims only that domain's work. It needs `CLAIM_JOBS` in that domain, and is refused without it.
- **A shared worker group** (`Domain` null) is offered every domain with claimable work in turn. A domain whose `CLAIM_JOBS` grant its claimant lacks is skipped (it misses its turn) and logged at Error once per claimant and domain. A shared claim is **never refused** for missing grants: it answers no job, so a shared claimant granted nowhere shows only through those Errors, never as `WorkerInfo.Fault` = `CLAIM_REFUSED`.
- **An exclusion** (`ISchedulingAdministration.AddDomainExclusionAsync( domain, jobType )`; null job type: every job type) leaves the domain's work of that job type to its dedicated groups. Shared claims pass it over, except an occurrence the claiming worker itself holds, which it re-takes. It is not a permission: it denies and authorizes no one.
- **Excluded work with no dedicated group is never claimed.** The exclusion listing shows, per exclusion, `OldestDue`: the due time of the oldest due work it covers. A time far in the past means nothing claims it.
- Coordinator grants are qualified by domain as well as claimant: renewing, releasing and reporting a run need the grant in the run's domain.

## Triggers

| `RunTriggers` | Started because | `ScheduledFor` |
|---|---|---|
| `SCHEDULE` | The occurrence's first claim, within the misfire threshold | The occurrence |
| `MISFIRE` | The first claim of an occurrence late beyond the threshold (also the trigger of a `SKIPPED` run) | The late occurrence |
| `RETRY` | Any later claim of the occurrence: a retry after a failure, or a claim again after a crash | The same occurrence |
| `MANUAL` | The first claim of a run-now occurrence | The time run-now was requested |

## Misfire policies

An occurrence is **misfired** when the claim finds it, never claimed before and not `MANUAL`, overdue by more than `MisfirePolicy.Threshold` (default 5 min), for instance because no worker ran, the schedule was paused, or every worker was busy.

| `MisfireHandlings` | Runs the misfired occurrence | Then the next occurrence is |
|---|---|---|
| `FIRE_ONCE` (default) | Once, as `MISFIRE` | The first slot after its conclusion. Every missed slot is coalesced into that one run |
| `SKIP` | Never: it is marked `SKIPPED` | The first slot after the skip |
| `RUN_ALL` | Yes, and every other missed slot after it, one occurrence each, in order | The slot after the concluded one, even in the past, so the backlog is worked through |

Example, hourly interval, workers down from 09:00 to 12:30: `FIRE_ONCE` runs 09:00 once and continues at 13:00. `SKIP` records 09:00 as skipped and continues at 13:00. `RUN_ALL` runs 09:00, 10:00, 11:00 and 12:00 in turn, then 13:00.

The same rule applies to slots that elapse while a run executes: `FIRE_ONCE` and `SKIP` drop them, `RUN_ALL` runs them afterwards. An interval keeps its grid: occurrences stay on `anchor + k × Interval`, never drifting to "completion time + Interval".

## Retry and backoff

- `RetryPolicy.MaximumAttempts` counts the first attempt (default 3; 1 disables retries). `FAILED` and `TIMED_OUT` both retry.
- After the *n*-th claim fails (`Attempt` = *n*), the occurrence returns to `PENDING`, due `Backoff × 2^(n−1)` after the report: with the default `Backoff` of 1 min, retries come 1 min, then 2 min, after each failure.
- A retry ignores the misfire threshold. It runs as `RETRY` however late it is claimed.
- When attempts run out, the occurrence is `FAILED`, and the next occurrence is created as it would be after a success.
- A claim again after a crash uses an attempt too, with no backoff (the occurrence is due at once).
- A pause during backoff holds the retry until resume.

## Pause, resume, disable, enable, delete

Each changes the schedule's flag and its occurrences' statuses, under the schedule's lock (DECISIONS D31); each is a no-op when already in effect.

| Action | `PENDING` | `PAUSED` | `IN_PROGRESS` | `PAUSING` | `CANCELLING` | Then |
|---|---|---|---|---|---|---|
| Pause | `PAUSED` | | `PAUSING` | | stays | |
| Resume (even while disabled) | | `PENDING` (`RUN_ALL` with a count: `SKIPPED` if the count does not reach it) | | `IN_PROGRESS` | | `RUN_ALL`: the missed times are inserted; the count (needed past 7 days when anything was missed, or past the domain's `MaximumResumeOccurrences`, 1,000 by default) says how many missed occurrences run, most recent first |
| Disable (cancel, the default) | `CANCELLED` | `CANCELLED` | `CANCELLING` | `CANCELLING` | | none created while disabled; a second disable changes nothing |
| Disable with keep | `CANCELLED` if after now | `CANCELLED` if after now | | | | earlier work still runs |
| Enable | | `PENDING` if not paused | | | `IN_PROGRESS`, or `PAUSING` while paused | future, never-claimed `CANCELLED` occurrences wait again (`PENDING`, or `PAUSED` while paused); with none, the next occurrence after now, unless one is live |
| Delete | `CANCELLED` | `CANCELLED` | `CANCELLING` | `CANCELLING` | | none created again; readable, unlisted, every other action 409 |

A running occurrence's report: `PAUSING` → `COMPLETED` on success, else `PAUSED`; `CANCELLING` → `COMPLETED`, else `CANCELLED`.

Terminal statuses never change, with one exception: enable revives the future occurrences a disable cancelled, so a short disable loses nothing; the ones whose time passed while disabled stay `CANCELLED`.

After a pause, the claim applies the misfire policy to what came due: `FIRE_ONCE` runs the late occurrence once, `SKIP` skips it, both then continue after now; `RUN_ALL` runs every missed occurrence, inserted by the resume.

## Run-now

`RunNowAsync` creates a `MANUAL` occurrence, scheduled for and due at now. A worker claims it like any due occurrence, as `MANUAL` (DECISIONS D10, D30).

- It never moves the schedule's other occurrences, and its conclusion creates none.
- It is **accepted while a run is in progress**: the manual occurrence waits for that run to end (one run per schedule at a time), unless the schedule allows multiple instances and the domain's limit leaves room.
- It is **refused with `RunNowRefusedException`** (409 over HTTP) while the schedule is disabled (`DISABLED`) or paused (`PAUSED`), or while an earlier manual occurrence is still pending (`MANUAL_PENDING`).
- A manual occurrence is **retried** on failure like any occurrence.
- It has no priority of its own: within its domain, claims take due work oldest first, so it may wait behind older due occurrences of the domain.
- It works on an exhausted schedule.

## The clock

Every time-based decision (due-ness, misfire, lease expiry, retry and next-occurrence times, run and audit timestamps) reads one clock, `ISchedulingClock`, inside the deciding transaction:

- `DatabaseClock` (the default) uses the database's time, so several scheduler hosts on one Postgres store agree, whatever their own clock skew. On SQLite this is the host's clock, so a SQLite store is single-host.
- `TimeProviderClock( TimeProvider )` is for tests and single-host deployments. With it, several hosts' clock skew must stay well under `LeaseDuration`.
- Registering a `TimeProvider` alone does not change the facades' clock. Workers use a `TimeProvider` only to stamp `WorkerInfo.LastPoll`. Their poll, heartbeat, timeout and grace waits are real timers.

All times are UTC (`DateTimeKind.Utc` from both stores). Cron is evaluated in the recurrence's IANA time zone.

## What's possible, and what's not

| Possible | Not possible |
|---|---|
| Cron (five fields, in an IANA time zone) or a fixed interval, inside an optional `NotBefore`/`NotAfter` window | A one-off schedule. Use a window holding one occurrence, or run-now |
| Per-schedule misfire policy, retry policy and timeout (up to about 49.7 days) | Seconds in cron, or sub-second durations (every duration must be whole seconds) |
| Run-now, pause, resume, disable (cancel or keep), enable, soft delete | Passing different parameters to one run, or cancelling a running job through the API (a disable or delete lets it finish) |
| Changing the definition, including job type and payload | Changing `Domain` or `Owner` |
| Tenant scoping by `Domain`, owner principals, per-job-type payload validation | Listing across domains |
| Many scheduler hosts on one Postgres store; workers in-process or remote over HTTP | Exactly-once execution, job chaining, priorities |
| Worker groups dedicated to one job type, to one domain (tenant), or both; shared groups served by a rotation over the domains | Two runs of one schedule at once, unless it allows multiple instances (or a handler was detached) |
| Excluding a domain's work (of one job type, or of all) from shared groups | Priorities between domains, or a rotation shared by several coordinator instances (each rotates on its own) |
| Run history per schedule, kept after a (soft) delete; retention (opt-in) removes ended occurrences with their runs after 30 days, deleted schedules after 90 | Keeping history forever with retention on, or retention per domain (its periods are the host's) |

## Pitfalls

- **Handlers must be idempotent on `(Schedule, ScheduledFor)`.** At-least-once is the contract, and a detached handler can overlap its own retry. See `scheduling-job-handler`.
- **A `SKIP` threshold shorter than the claim latency skips live occurrences.** Misfire is judged at claim time. When workers are saturated or polls are slow, a tight threshold turns "late" into "skipped". Keep `Threshold` well above `PollInterval` plus the longest expected queueing.
- **A schedule never overlaps itself, unless it allows multiple instances.** A run longer than the interval coalesces (`FIRE_ONCE`, `SKIP`) or queues (`RUN_ALL`) the slots it covers. Size `Timeout` and the interval accordingly, or set `AllowMultipleInstances`, whose handlers must then tolerate overlapping runs.
- **Retention removes run history.** With `AddScheduleRetention`, ended occurrences and their runs older than `RetentionPeriod` (30 days) are gone, and deleted schedules with everything they had after `DeletedScheduleRetentionPeriod` (90 days). It always keeps each schedule's latest occurrence of the recurrence, so a removed time is never re-created and run again. `State.LastRun` stays on the schedule.
- **Durations are whole seconds.** `Interval`, `Threshold`, `Backoff` and `Timeout` must be whole seconds, or the call fails with `ArgumentException` (400). `Interval` must be at least 1 s and a specified `Timeout` at least 5 s (a zero `Timeout` means "use the default"). `Threshold` must be at least the host's `MinimumMisfireThreshold` (default 15 s), which stops a tiny threshold from skipping nearly every occurrence under `SKIP`.
- **Alert on the worker's refusal Errors** (a refused claim, a claim lost to refused renewals, a dropped report naming `REPORT_COMPLETION`) and on `WorkerInfo.Fault`, and on the coordinator's `Claimant … is not granted CLAIM_JOBS in domain …` Errors: a shared group missing a domain's grant never shows a fault. A missing grant does not stop a worker; it re-executes runs until granted (see Guarantees).
- **Run-now during a run is queued, not refused;** a second run-now before the first is claimed is refused (409, `MANUAL_PENDING`).
- **A paused schedule holds everything:** due occurrences, a pending manual run, a pending retry (all `PAUSED`); a run in progress finishes (`PAUSING`). On resume, a late occurrence goes through the misfire policy; `RUN_ALL` after a long pause needs a count.
- **A delete does not stop a run in progress:** it finishes as `CANCELLING`, and its report is recorded.
- **Deleting a schedule mid-run cancels the handler** at the worker's next heartbeat (the renewal answers false, which is a lost claim). Its completion is recorded nowhere.
- **`LeaseDuration` must comfortably exceed a renewal's round trip**, plus any forward step of the database clock. Workers renew at least three times per window (the lease less 0.5 s) and give up a claim they could not renew within it, so a lease too short for the network loses claims and re-executes runs.
- **Two worker processes on one machine need distinct claimants.** The claimant defaults to the machine name, and identical `claimant/number` holders take each other's runs as their own.
- **A worker group with no `JobType` claims every job type.** If its host lacks the handler, each such run fails with "No handler registered" and burns an attempt.
- **An exclusion without a dedicated worker group strands the work.** Excluded work is claimed only by dedicated groups of its domain; watch the exclusions' `OldestDue`.
- **A shared group's claimant needs `CLAIM_JOBS` in every domain it should serve.** A domain it lacks is skipped with one Error per claimant and domain, and its work waits for another group.
- **Workers never reach the database.** Code that wants schedule state from a worker or handler goes through `IScheduler` like any other client, with a principal.

## Which skill next

| Task | Skill |
|---|---|
| Wiring `AddScheduling`, the SQLite or Postgres store and its migration, `ISecurityManager` and grants, endpoints, base paths and policies, the clock, job types and payload validators | `scheduling-host` |
| Running workers in-process or remotely: `AddSchedulingWorkers`, groups, claimants and numbering, `ExecutionCoordinatorClient`, coordinator grants, `WorkerOptions`, worker management endpoints | `scheduling-workers` |
| Writing a job handler or factory: context, timeout, cancellation, outcomes, idempotency, DI scope, disposal, detach | `scheduling-job-handler` |
| Creating and managing schedules through `IScheduler` or `SchedulerClient`: recurrence, policies, run-now, runs, errors, permissions | `scheduling-api` |

The D-numbers cited here refer to `docs/DECISIONS.md` in the Pug.Scheduling repository (https://github.com/NDWX/Pug.Scheduling).
